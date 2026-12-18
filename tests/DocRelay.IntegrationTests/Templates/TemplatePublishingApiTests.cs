using System.Net;
using System.Text.Json;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using static DocRelay.IntegrationTests.Templates.TemplateTestKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T03-T01 acceptance on the real pipeline (business sessions, CSRF, RLS as the runtime role, durable idempotency, the
/// admission gate): criterion 1 (published versions never change), 2 (a clone opens an independent draft), 3 (archive leaves
/// new selection but keeps history), with the approved design T03 §7, §14 and ADR-022 (two preconditions on publish).
/// Matrix rows PUB-1 to PUB-10, ARC-1 to ARC-3, ARC-5, DUP-1 to DUP-8, IMM-5, IMM-7, AUZ-1, AUD-1, ADM-1, ADM-2.
/// Expectations come from the design and the contract, not from the implementation.
/// </summary>
public sealed class TemplatePublishingApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TemplateTestKit kit = null!;

    public async ValueTask InitializeAsync() => kit = await TemplateTestKit.CreateAsync(fixture, nameof(TemplatePublishingApiTests), probe: true);

    public ValueTask DisposeAsync() => kit.DisposeAsync();

    // ---------- publish ----------

    [Fact]
    public async Task PUB_1_publish_promotes_the_open_draft_in_place_and_moves_the_pointer()
    {
        var (id, templateTag) = await kit.TemplateAsync("Onboarding", "Bring documents", Field("b", 1), Field("a", 0));
        var (draftId, draftTag, draft) = await kit.DraftAsync(id);
        var audits = await AuditsAsync("template.published");

        using var published = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.Equal("no-store", published.Headers.CacheControl?.ToString());
        var body = await JsonAsync(published);
        Assert.Equal((draftId, 1, true, "2"), (body.GetProperty("id").GetGuid(), body.GetProperty("revision").GetInt32(),
            body.GetProperty("published").GetBoolean(), body.GetProperty("version").GetString()));
        Assert.Equal(draft.GetProperty("fields").GetRawText(), body.GetProperty("fields").GetRawText());
        Assert.NotEqual(draftTag, ETag(published));

        using var version = await kit.GetVersionAsync(kit.Owner.Browser, id, draftId);
        Assert.Equal((ETag(published), body.GetRawText()), (ETag(version), (await JsonAsync(version)).GetRawText()));
        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        var template = await JsonAsync(view);
        Assert.Equal(("published", draftId, "2", "Bring documents"), (template.GetProperty("status").GetString(),
            template.GetProperty("latestPublishedVersionId").GetGuid(), template.GetProperty("version").GetString(), template.GetProperty("description").GetString()));
        Assert.Equal(("Onboarding", true), (await Admin.ScalarAsync<string>(kit.Db, "SELECT name FROM templates.template_versions WHERE id = $1", draftId),
            await Admin.ScalarAsync<bool>(kit.Db, "SELECT published_at IS NOT NULL FROM templates.template_versions WHERE id = $1", draftId)));
        Assert.Equal(audits + 1, await AuditsAsync("template.published"));

        using var noDraft = await kit.GetDraftAsync(kit.Owner.Browser, id);
        Assert.Equal(HttpStatusCode.NotFound, noDraft.StatusCode);
    }

    [Fact]
    public async Task PUB_2_publish_needs_at_least_one_required_item()
    {
        foreach (var fields in new[] { new[] { Optional("o", 0) }, Array.Empty<string>() })
        {
            var (id, templateTag) = await kit.TemplateAsync("T", null, fields);
            var (_, draftTag, _) = await kit.DraftAsync(id);
            using var refused = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            var problem = await JsonAsync(refused);
            Assert.Equal("DOMAIN_VALIDATION_FAILED", problem.GetProperty("code").GetString());
            var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
            Assert.Equal(("fields", "REQUIRED"), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()));
            await AssertStillDraftAsync(id, draftTag, templateTag);
        }
    }

    [Fact]
    public async Task PUB_3_each_stale_or_foreign_precondition_is_412_and_a_missing_or_wildcard_one_is_428()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        var staleDraft = TemplateTagFor("template-version", draftId, 9);
        var staleTemplate = TemplateTagFor("template", id, 9);
        var cases = new (string? Draft, string? Template, HttpStatusCode Status)[]
        {
            (staleDraft, templateTag, HttpStatusCode.PreconditionFailed),          // draft only stale
            (draftTag, staleTemplate, HttpStatusCode.PreconditionFailed),          // template only stale
            (staleDraft, staleTemplate, HttpStatusCode.PreconditionFailed),        // both stale
            (draftTag, draftTag, HttpStatusCode.PreconditionFailed),               // a draft tag in X-Template-If-Match
            (templateTag, draftTag, HttpStatusCode.PreconditionFailed),            // swapped
            (draftTag, "W/" + templateTag, HttpStatusCode.PreconditionFailed),     // weak
            (draftTag, templateTag + ", " + templateTag, HttpStatusCode.PreconditionFailed), // a list
            (draftTag, null, HttpStatusCode.PreconditionRequired),                 // missing template precondition
            (null, templateTag, HttpStatusCode.PreconditionRequired),              // missing If-Match
            (draftTag, "*", HttpStatusCode.PreconditionRequired),                  // wildcard
            (draftTag, templateTag + ", *", HttpStatusCode.PreconditionRequired),  // wildcard inside a list
            ("*", templateTag, HttpStatusCode.PreconditionRequired),               // wildcard If-Match
        };
        foreach (var (draft, template, status) in cases)
        {
            using var response = await kit.PublishAsync(kit.Owner.Browser, id, draft, template);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(status == HttpStatusCode.PreconditionFailed ? "VERSION_MISMATCH" : "PRECONDITION_REQUIRED", await CodeAsync(response));
        }

        await AssertStillDraftAsync(id, draftTag, templateTag);
    }

    [Fact]
    public async Task PUB_4_an_archived_template_with_an_open_draft_is_409_with_current_tags()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        using var archived = await kit.ArchiveAsync(kit.Owner.Browser, id, templateTag);
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        using var stale = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode); // archive bumped the template version
        using var refused = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, ETag(archived));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("STATE_CONFLICT", await CodeAsync(refused));
        Assert.Equal("draft", await Admin.ScalarAsync<string>(kit.Db, "SELECT status FROM templates.template_versions WHERE template_id = $1", id));
    }

    [Fact]
    public async Task PUB_5_without_an_open_draft_publish_is_404()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (versionId, versionTag) = await kit.PublishOwnerAsync(id);
        using var missing = await kit.PublishAsync(kit.Owner.Browser, id, versionTag, await kit.TemplateTagAsync(id));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var unknown = await kit.PublishAsync(kit.Owner.Browser, Guid.NewGuid(), versionTag, await kit.TemplateTagAsync(id));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        _ = versionId;
    }

    [Fact]
    public async Task PUB_6_a_lost_response_replays_byte_identical_even_after_a_new_draft_grew()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        var key = NewKey();
        using var first = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag, key);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var body = await first.Content.ReadAsStringAsync(Ct);
        var audits = await AuditsAsync("template.published");

        using (var replay = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag, key))
        {
            Assert.Equal((HttpStatusCode.OK, body, ETag(first)), (replay.StatusCode, await replay.Content.ReadAsStringAsync(Ct), ETag(replay)));
        }

        // A new draft is created and grows; the replay still returns the receipt's (immutable) version, byte-identical.
        using var created = await kit.CreateDraftAsync(kit.Owner.Browser, id, await kit.TemplateTagAsync(id));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var grown = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Large(20)), ETag(created));
        Assert.Equal(HttpStatusCode.OK, grown.StatusCode);
        using (var replay = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag, key))
        {
            Assert.Equal((HttpStatusCode.OK, body, ETag(first)), (replay.StatusCode, await replay.Content.ReadAsStringAsync(Ct), ETag(replay)));
        }

        Assert.Equal(audits, await AuditsAsync("template.published"));
    }

    [Fact]
    public async Task PUB_7_the_fingerprint_binds_the_route_and_both_original_preconditions()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);

        // After a 412 the reservation is dropped: the same key with corrected tags runs and succeeds.
        var key = NewKey();
        using (var stale = await kit.PublishAsync(kit.Owner.Browser, id, TemplateTagFor("template-version", draftId, 9), templateTag, key))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        }

        using (var corrected = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag, key))
        {
            Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
        }

        // After a completed request: another template, another If-Match, another X-Template-If-Match → 409.
        var (other, otherTemplateTag) = await kit.TemplateAsync("U", null, Field("a", 0));
        var (_, otherDraftTag, _) = await kit.DraftAsync(other);
        foreach (var (target, draft, template) in new[] { (other, otherDraftTag, otherTemplateTag), (id, otherDraftTag, templateTag), (id, draftTag, otherTemplateTag) })
        {
            using var conflict = await kit.PublishAsync(kit.Owner.Browser, target, draft, template, key);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("IDEMPOTENCY_CONFLICT", await CodeAsync(conflict));
        }

        // The same key on another operation is independent (the scope includes the operation).
        using var archive = await kit.ArchiveAsync(kit.Owner.Browser, other, otherTemplateTag, key);
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
    }

    [Fact]
    public async Task PUB_8_a_stored_fault_in_the_draft_is_500_without_content_and_nothing_is_published()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        await Admin.ExecAsync(kit.Db, "UPDATE templates.template_fields SET config = '{\"schemaVersion\":9}'::jsonb WHERE template_version_id = $1", draftId);
        var audits = await AuditsAsync("template.published");
        using var failed = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.DoesNotContain("schemaVersion", await failed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(("draft", 1L), (await Admin.ScalarAsync<string>(kit.Db, "SELECT status FROM templates.template_versions WHERE id = $1", draftId),
            await Admin.ScalarAsync<long>(kit.Db, "SELECT version FROM templates.template_versions WHERE id = $1", draftId)));
        Assert.Equal(audits, await AuditsAsync("template.published"));
    }

    [Fact]
    public async Task PUB_9_republishing_moves_the_pointer_forward_and_keeps_revision_1()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (first, firstTag) = await kit.PublishOwnerAsync(id);
        using var created = await kit.CreateDraftAsync(kit.Owner.Browser, id, await kit.TemplateTagAsync(id));
        using var replaced = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("b", 0)), ETag(created));
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        var (second, _) = await kit.PublishOwnerAsync(id);
        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        Assert.Equal(second, (await JsonAsync(view)).GetProperty("latestPublishedVersionId").GetGuid());
        using var revision1 = await kit.GetVersionAsync(kit.Owner.Browser, id, first);
        Assert.Equal((firstTag, "a"), (ETag(revision1), (await JsonAsync(revision1)).GetProperty("fields")[0].GetProperty("fieldKey").GetString()));
        using var list = await kit.ListVersionsAsync(kit.Owner.Browser, id);
        Assert.Equal([second, first], (await JsonAsync(list)).GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetGuid()).ToArray());
    }

    [Fact]
    public async Task PUB_10_a_metadata_change_committed_before_the_template_lock_makes_publish_412()
    {
        var (id, templateTag) = await kit.TemplateAsync("Old name", "Old description", Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        var member = await kit.MemberAsync("member");
        // Parked inside the handler, immediately before RS-40 (after the pre-dispatch measure and the idempotency reservation).
        var parked = kit.Probe.Park(ProbePoint.BeforeTemplateLock, when: t => t == id);
        var publish = kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag);
        await parked.Reached.WaitAsync(Ct);
        using (var renamed = await kit.PatchAsync(member.Browser, id, """{"name":"New name","description":"New description"}""", templateTag))
        {
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        parked.Release();
        using (var stale = await publish)
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        }

        kit.Probe.Off(ProbePoint.BeforeTemplateLock);
        using var retried = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, await kit.TemplateTagAsync(id));
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        var versionId = (await JsonAsync(retried)).GetProperty("id").GetGuid();
        Assert.Equal(("New name", "New description"), (await Admin.ScalarAsync<string>(kit.Db, "SELECT name FROM templates.template_versions WHERE id = $1", versionId),
            await Admin.ScalarAsync<string>(kit.Db, "SELECT description FROM templates.template_versions WHERE id = $1", versionId)));

        // A later rename leaves the version's name snapshot unchanged.
        using (var later = await kit.PatchAsync(kit.Owner.Browser, id, """{"name":"Later"}""", await kit.TemplateTagAsync(id)))
        {
            Assert.Equal(HttpStatusCode.OK, later.StatusCode);
        }

        Assert.Equal("New name", await Admin.ScalarAsync<string>(kit.Db, "SELECT name FROM templates.template_versions WHERE id = $1", versionId));
    }

    // ---------- archive ----------

    [Fact]
    public async Task ARC_1_archive_changes_only_the_template_row_from_draft_or_published_with_an_open_draft()
    {
        var (never, neverTag) = await kit.TemplateAsync("Never", null, Field("a", 0));
        var (pub, _) = await kit.TemplateAsync("Pub", null, Field("a", 0));
        await kit.PublishOwnerAsync(pub);
        using (var draft = await kit.CreateDraftAsync(kit.Owner.Browser, pub, await kit.TemplateTagAsync(pub)))
        {
            Assert.Equal(HttpStatusCode.Created, draft.StatusCode);
        }

        foreach (var (id, tag) in new[] { (never, neverTag), (pub, await kit.TemplateTagAsync(pub)) })
        {
            var versionsBefore = await VersionsAsync(id);
            var audits = await AuditsAsync("template.archived");
            var pointer = await Admin.ScalarAsync<string>(kit.Db, "SELECT coalesce(current_published_version_id::text, '') FROM templates.templates WHERE id = $1", id);
            using var archived = await kit.ArchiveAsync(kit.Owner.Browser, id, tag);
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
            var view = await JsonAsync(archived);
            Assert.Equal("archived", view.GetProperty("status").GetString());
            Assert.NotEqual(tag, ETag(archived));
            Assert.Equal(versionsBefore, await VersionsAsync(id));
            Assert.Equal(pointer, await Admin.ScalarAsync<string>(kit.Db, "SELECT coalesce(current_published_version_id::text, '') FROM templates.templates WHERE id = $1", id));
            Assert.Equal(audits + 1, await AuditsAsync("template.archived"));
        }
    }

    [Fact]
    public async Task ARC_2_after_archive_every_write_is_409_and_history_stays_readable()
    {
        var (id, _) = await kit.TemplateAsync("T", "D", Field("a", 0));
        var (versionId, versionTag) = await kit.PublishOwnerAsync(id);
        using var draft = await kit.CreateDraftAsync(kit.Owner.Browser, id, await kit.TemplateTagAsync(id));
        var draftTag = ETag(draft);
        using var archived = await kit.ArchiveAsync(kit.Owner.Browser, id, await kit.TemplateTagAsync(id));
        var tag = ETag(archived);
        using var before = await kit.GetVersionAsync(kit.Owner.Browser, id, versionId);
        var bytes = await before.Content.ReadAsStringAsync(Ct);
        var versionsBefore = await VersionsAsync(id);

        // One after another (a burst from one user would meet the per-principal admission limits, a 429 by design).
        var writes = new Func<Task<HttpResponseMessage>>[]
        {
            () => kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("z", 0)), draftTag),
            () => kit.PatchAsync(kit.Owner.Browser, id, """{"name":"X"}""", tag),
            () => kit.PatchAsync(kit.Owner.Browser, id, """{"description":"X"}""", tag),
            () => kit.CreateDraftAsync(kit.Owner.Browser, id, tag),
            () => kit.PublishAsync(kit.Owner.Browser, id, draftTag, tag),
            () => kit.ArchiveAsync(kit.Owner.Browser, id, tag),
        };
        foreach (var write in writes)
        {
            using var response = await write();
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("STATE_CONFLICT", await CodeAsync(response));
        }

        Assert.Equal(versionsBefore, await VersionsAsync(id));
        using var after = await kit.GetVersionAsync(kit.Owner.Browser, id, versionId);
        Assert.Equal((versionTag, bytes), (ETag(after), await after.Content.ReadAsStringAsync(Ct)));
        using var list = await kit.ListVersionsAsync(kit.Owner.Browser, id);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var frozenDraft = await kit.GetDraftAsync(kit.Owner.Browser, id);
        Assert.Equal((HttpStatusCode.OK, draftTag), (frozenDraft.StatusCode, ETag(frozenDraft)));
    }

    [Fact]
    public async Task ARC_3_archived_templates_leave_the_default_list_and_appear_on_request()
    {
        var (id, tag) = await kit.TemplateAsync("Archived one", null, Field("a", 0));
        await kit.TemplateAsync("Active one", null, Field("a", 0));
        using (var archived = await kit.ArchiveAsync(kit.Owner.Browser, id, tag))
        {
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        }

        using var all = await kit.ListAsync(kit.Owner.Browser);
        Assert.Equal(["Active one"], (await JsonAsync(all)).GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("name").GetString()).ToArray());
        using var onlyArchived = await kit.ListAsync(kit.Owner.Browser, "?status=archived");
        Assert.Equal(["Archived one"], (await JsonAsync(onlyArchived)).GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("name").GetString()).ToArray());
    }

    [Fact]
    public async Task ARC_5_archive_precedence_and_replay()
    {
        var (id, tag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var failures = await AuditsAsync("template.archived");
        using (var stale = await kit.ArchiveAsync(kit.Owner.Browser, id, TemplateTagFor("template", id, 9)))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        }

        Assert.Equal(failures, await AuditsAsync("template.archived")); // no audit on failure

        using (var missing = await kit.ArchiveAsync(kit.Owner.Browser, id, null))
        {
            Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        }

        var key = NewKey();
        using var first = await kit.ArchiveAsync(kit.Owner.Browser, id, tag, key);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var audits = await AuditsAsync("template.archived");
        using var replay = await kit.ArchiveAsync(kit.Owner.Browser, id, tag, key);
        Assert.Equal((HttpStatusCode.OK, ETag(first)), (replay.StatusCode, ETag(replay)));
        Assert.Equal(audits, await AuditsAsync("template.archived"));
        using var again = await kit.ArchiveAsync(kit.Owner.Browser, id, ETag(first));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    // ---------- duplicate ----------

    [Fact]
    public async Task DUP_1_a_copy_of_the_open_draft_is_an_independent_new_draft_with_equal_values_and_new_ids()
    {
        var (source, _) = await kit.TemplateAsync("Source", "Source description", Field("b", 1, "Second"), Optional("a", 0));
        var sourceBefore = await SourceStateAsync(source);
        var audits = await AuditsAsync("template.duplicated");
        using var copy = await kit.DuplicateAsync(kit.Owner.Browser, source);
        Assert.Equal(HttpStatusCode.Created, copy.StatusCode);
        var view = await JsonAsync(copy);
        var copyId = view.GetProperty("id").GetGuid();
        Assert.Equal($"/api/v1/workspaces/{kit.WorkspaceId:D}/templates/{copyId:D}", copy.Headers.Location?.ToString());
        Assert.Equal(("Source", "Source description", "draft", JsonValueKind.Null, "1"), (view.GetProperty("name").GetString(), view.GetProperty("description").GetString(),
            view.GetProperty("status").GetString(), view.GetProperty("latestPublishedVersionId").ValueKind, view.GetProperty("version").GetString()));
        Assert.Equal(audits + 1, await AuditsAsync("template.duplicated"));

        // Equal stored values (config as jsonb and as text, configuration version), new ids everywhere.
        Assert.Equal(await FieldValuesAsync(source), await FieldValuesAsync(copyId));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(kit.Db, """
            SELECT count(*) FROM templates.template_fields c JOIN templates.template_versions cv ON cv.id = c.template_version_id
            WHERE cv.template_id = $1
              AND (c.id IN (SELECT f.id FROM templates.template_fields f JOIN templates.template_versions v ON v.id = f.template_version_id WHERE v.template_id = $2)
                   OR cv.id IN (SELECT v.id FROM templates.template_versions v WHERE v.template_id = $2))
            """, copyId, source));
        var (_, _, copyDraft) = await kit.DraftAsync(copyId);
        Assert.Equal(1, copyDraft.GetProperty("revision").GetInt32());
        Assert.Equal(sourceBefore, await SourceStateAsync(source));
    }

    [Fact]
    public async Task DUP_1b_the_name_and_description_come_from_the_selected_revision()
    {
        // Published V with snapshot name "A"; the template renamed to "B" without an open draft: the copy is "A".
        var (published, _) = await kit.TemplateAsync("A", "Published description", Field("a", 0));
        await kit.PublishOwnerAsync(published);
        using (var renamed = await kit.PatchAsync(kit.Owner.Browser, published, """{"name":"B"}""", await kit.TemplateTagAsync(published)))
        {
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        using (var copy = await kit.DuplicateAsync(kit.Owner.Browser, published))
        {
            var view = await JsonAsync(copy);
            Assert.Equal(("A", "Published description"), (view.GetProperty("name").GetString(), view.GetProperty("description").GetString()));
        }

        // An open-draft V: the template's current name.
        var (draft, tag) = await kit.TemplateAsync("Draft name", "Draft description", Field("a", 0));
        using (var renamed = await kit.PatchAsync(kit.Owner.Browser, draft, """{"name":"Renamed draft"}""", tag))
        {
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        using var draftCopy = await kit.DuplicateAsync(kit.Owner.Browser, draft);
        var draftView = await JsonAsync(draftCopy);
        Assert.Equal(("Renamed draft", "Draft description"), (draftView.GetProperty("name").GetString(), draftView.GetProperty("description").GetString()));
    }

    [Fact]
    public async Task DUP_2_without_an_open_draft_the_copy_is_the_current_published_version()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("first", 0));
        await kit.PublishOwnerAsync(id);
        using (var created = await kit.CreateDraftAsync(kit.Owner.Browser, id, await kit.TemplateTagAsync(id)))
        using (var replaced = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("second", 0)), ETag(created)))
        {
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        }

        await kit.PublishOwnerAsync(id); // revision 2 is current; no open draft
        using var copy = await kit.DuplicateAsync(kit.Owner.Browser, id);
        var (_, _, draft) = await kit.DraftAsync((await JsonAsync(copy)).GetProperty("id").GetGuid());
        Assert.Equal("second", draft.GetProperty("fields")[0].GetProperty("fieldKey").GetString());
    }

    [Fact]
    public async Task DUP_3_the_copy_and_the_source_are_independent_afterwards()
    {
        var (source, _) = await kit.TemplateAsync("S", null, Field("a", 0));
        using var copyResponse = await kit.DuplicateAsync(kit.Owner.Browser, source);
        var copy = (await JsonAsync(copyResponse)).GetProperty("id").GetGuid();
        var sourceFields = await FieldValuesAsync(source);

        var (_, copyDraftTag, _) = await kit.DraftAsync(copy);
        using (var replaced = await kit.ReplaceAsync(kit.Owner.Browser, copy, FieldsBody(Field("changed", 0)), copyDraftTag))
        {
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        }

        await kit.PublishOwnerAsync(copy);
        Assert.Equal(sourceFields, await FieldValuesAsync(source));
        var copyFields = await FieldValuesAsync(copy);
        var (_, sourceDraftTag, _) = await kit.DraftAsync(source);
        using (var replaced = await kit.ReplaceAsync(kit.Owner.Browser, source, FieldsBody(Field("other", 0)), sourceDraftTag))
        {
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        }

        Assert.Equal(copyFields, await FieldValuesAsync(copy));
    }

    [Fact]
    public async Task DUP_4_an_archived_source_can_be_copied_and_stays_archived()
    {
        var (source, tag) = await kit.TemplateAsync("S", null, Field("a", 0));
        using var archived = await kit.ArchiveAsync(kit.Owner.Browser, source, tag);
        var before = await SourceStateAsync(source);
        using var copy = await kit.DuplicateAsync(kit.Owner.Browser, source);
        Assert.Equal(HttpStatusCode.Created, copy.StatusCode);
        Assert.Equal("draft", (await JsonAsync(copy)).GetProperty("status").GetString());
        Assert.Equal(before, await SourceStateAsync(source));
        Assert.Equal("archived", await Admin.ScalarAsync<string>(kit.Db, "SELECT status FROM templates.templates WHERE id = $1", source));
    }

    [Fact]
    public async Task DUP_5_a_stored_fault_in_the_source_is_500_and_nothing_is_inserted()
    {
        var (source, _) = await kit.TemplateAsync("S", null, Field("a", 0));
        await Admin.ExecAsync(kit.Db, "UPDATE templates.template_fields SET config = '{\"schemaVersion\":9}'::jsonb WHERE workspace_id = $1", kit.WorkspaceId);
        var counts = await CountsAsync();
        var audits = await AuditsAsync("template.duplicated");
        using var failed = await kit.DuplicateAsync(kit.Owner.Browser, source);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(counts, await CountsAsync());
        Assert.Equal(audits, await AuditsAsync("template.duplicated")); // no audit on failure
    }

    [Fact]
    public async Task DUP_6_the_copy_is_one_committed_snapshot_of_the_selected_revision_never_a_mix()
    {
        var (source, tag) = await kit.TemplateAsync("Old name", "Old description", Field("old", 0));
        var (_, draftTag, _) = await kit.DraftAsync(source);
        var member = await kit.MemberAsync("member");
        // Parked right after the conditioned load: a field replace and a rename then commit before the handler continues.
        var parked = kit.Probe.Park(ProbePoint.AfterSourceLoad);
        var duplicate = kit.DuplicateAsync(kit.Owner.Browser, source);
        await parked.Reached.WaitAsync(Ct);
        using (var replaced = await kit.ReplaceAsync(member.Browser, source, FieldsBody(Field("new", 0)), draftTag))
        {
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        }

        using (var renamed = await kit.PatchAsync(member.Browser, source, """{"name":"New name","description":"New description"}""", tag))
        {
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        parked.Release();
        using var copy = await duplicate;
        Assert.Equal(HttpStatusCode.Created, copy.StatusCode);
        var view = await JsonAsync(copy);
        var (_, _, draft) = await kit.DraftAsync(view.GetProperty("id").GetGuid());
        Assert.Equal(("Old name", "Old description", "old"), (view.GetProperty("name").GetString(), view.GetProperty("description").GetString(),
            draft.GetProperty("fields")[0].GetProperty("fieldKey").GetString()));
    }

    [Fact]
    public async Task DUP_6b_a_source_that_changed_before_the_load_is_re_measured_and_copied_in_its_new_state()
    {
        var (source, _) = await kit.TemplateAsync("S", null, Field("old", 0));
        var (_, draftTag, _) = await kit.DraftAsync(source);
        var member = await kit.MemberAsync("member");
        var parked = kit.Probe.Park(ProbePoint.BeforeLoad);
        var duplicate = kit.DuplicateAsync(kit.Owner.Browser, source);
        await parked.Reached.WaitAsync(Ct);
        using (var replaced = await kit.ReplaceAsync(member.Browser, source, FieldsBody(Large(20)), draftTag))
        {
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        }

        parked.Release();
        using var copy = await duplicate;
        Assert.Equal(HttpStatusCode.Created, copy.StatusCode);
        var copyId = (await JsonAsync(copy)).GetProperty("id").GetGuid();
        Assert.Equal(await FieldValuesAsync(source), await FieldValuesAsync(copyId));
        Assert.All(kit.Probe.Materializations, static m => Assert.True(m.Covered, $"{m}"));
    }

    [Fact]
    public async Task DUP_7_a_lost_response_replays_the_same_copy_and_another_source_with_the_key_is_409()
    {
        var (source, _) = await kit.TemplateAsync("S", null, Field("a", 0));
        var (other, _) = await kit.TemplateAsync("O", null, Field("a", 0));
        var key = NewKey();
        using var first = await kit.DuplicateAsync(kit.Owner.Browser, source, key);
        var templates = await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.templates WHERE workspace_id = $1", kit.WorkspaceId);
        using var replay = await kit.DuplicateAsync(kit.Owner.Browser, source, key);
        Assert.Equal((HttpStatusCode.Created, (await JsonAsync(first)).GetProperty("id").GetGuid()), (replay.StatusCode, (await JsonAsync(replay)).GetProperty("id").GetGuid()));
        Assert.Equal(templates, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.templates WHERE workspace_id = $1", kit.WorkspaceId));
        using var conflict = await kit.DuplicateAsync(kit.Owner.Browser, other, key);
        Assert.Equal(("IDEMPOTENCY_CONFLICT", HttpStatusCode.Conflict), (await CodeAsync(conflict), conflict.StatusCode));
    }

    // ---------- IMM-5, IMM-7 ----------

    [Fact]
    public async Task IMM_5_a_published_revision_is_byte_identical_through_every_later_operation()
    {
        var (id, _) = await kit.TemplateAsync("T", "D", Field("a", 0), Optional("b", 1));
        var (first, firstTag) = await kit.PublishOwnerAsync(id);
        async Task<(string Tag, string Body, string Stored)> SnapshotAsync()
        {
            using var version = await kit.GetVersionAsync(kit.Owner.Browser, id, first);
            return (ETag(version), await version.Content.ReadAsStringAsync(Ct), await Admin.ScalarAsync<string>(kit.Db, """
                SELECT row_to_json(v)::text || (SELECT string_agg(f.field_key || f.config::text || f.label || coalesce(f.help_text, '') || f.position, ';' ORDER BY f.position)
                                                FROM templates.template_fields f WHERE f.template_version_id = v.id)
                FROM templates.template_versions v WHERE v.id = $1
                """, first));
        }

        var before = await SnapshotAsync();
        Assert.Equal(firstTag, before.Tag);
        using (var renamed = await kit.PatchAsync(kit.Owner.Browser, id, """{"name":"Renamed"}""", await kit.TemplateTagAsync(id))) { Assert.Equal(HttpStatusCode.OK, renamed.StatusCode); }
        using (var created = await kit.CreateDraftAsync(kit.Owner.Browser, id, await kit.TemplateTagAsync(id)))
        using (var replaced = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("z", 0)), ETag(created))) { Assert.Equal(HttpStatusCode.OK, replaced.StatusCode); }
        using (var described = await kit.PatchAsync(kit.Owner.Browser, id, """{"description":"New"}""", await kit.TemplateTagAsync(id))) { Assert.Equal(HttpStatusCode.OK, described.StatusCode); }
        await kit.PublishOwnerAsync(id);
        using (var archived = await kit.ArchiveAsync(kit.Owner.Browser, id, await kit.TemplateTagAsync(id))) { Assert.Equal(HttpStatusCode.OK, archived.StatusCode); }
        using (var copy = await kit.DuplicateAsync(kit.Owner.Browser, id)) { Assert.Equal(HttpStatusCode.Created, copy.StatusCode); }
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task IMM_7_the_field_guard_admits_100_fields_on_every_create_path()
    {
        var fields = Enumerable.Range(0, 100).Select(static i => Field($"k{i}", i)).ToArray();
        var (id, _) = await kit.TemplateAsync("Hundred", null, fields);                     // createTemplate
        await kit.PublishOwnerAsync(id);
        using (var draft = await kit.CreateDraftAsync(kit.Owner.Browser, id, await kit.TemplateTagAsync(id)))
        {
            Assert.Equal(HttpStatusCode.Created, draft.StatusCode);                          // createTemplateDraft
        }

        using var copy = await kit.DuplicateAsync(kit.Owner.Browser, id);                   // duplicateTemplate
        Assert.Equal(HttpStatusCode.Created, copy.StatusCode);
        Assert.Equal(100L, await Admin.ScalarAsync<long>(kit.Db, """
            SELECT count(*) FROM templates.template_fields f JOIN templates.template_versions v ON v.id = f.template_version_id WHERE v.template_id = $1
            """, (await JsonAsync(copy)).GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task IMM_7_negative_control_a_guard_that_never_finds_a_draft_breaks_every_create_path()
    {
        // The guard is evaluated on the create paths: with a never-true predicate, createTemplate fails (500) instead of 201.
        await Admin.ExecAsync(kit.Db, """
            CREATE OR REPLACE FUNCTION templates.guard_field_write() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $guard$
            BEGIN
              PERFORM 1 WHERE false;
              IF NOT FOUND THEN RAISE EXCEPTION 'never' USING ERRCODE = 'check_violation'; END IF;
              RETURN NEW;
            END
            $guard$
            """);
        using var created = await kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, Field("a", 0)));
        Assert.Equal(HttpStatusCode.InternalServerError, created.StatusCode);
    }

    [Fact]
    public async Task DUP_6c_a_source_that_grew_before_the_load_with_the_budget_full_is_503_and_nothing_is_inserted()
    {
        var (source, _) = await kit.TemplateAsync("S", null, Field("old", 0));
        var (_, draftTag, _) = await kit.DraftAsync(source);
        var member = await kit.MemberAsync("member");
        var parked = kit.Probe.Park(ProbePoint.BeforeLoad);
        var duplicate = kit.DuplicateAsync(kit.Owner.Browser, source);
        await parked.Reached.WaitAsync(Ct);
        using (var grown = await kit.ReplaceAsync(member.Browser, source, FieldsBody(Large(20)), draftTag))
        {
            Assert.Equal(HttpStatusCode.OK, grown.StatusCode);
        }

        var counts = await CountsAsync();
        var holders = await FillAsync(leave: 64 * 1024); // the re-measured source needs more than this to grow
        parked.Release();
        using (var refused = await duplicate)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.NotNull(refused.Headers.RetryAfter);
        }

        Assert.Equal(counts, await CountsAsync());
        Assert.All(kit.Probe.Materializations, static m => Assert.True(m.Covered, $"{m}"));
        holders.ForEach(static h => h.Dispose());
    }

    // ---------- AUZ-1, AUD-1, ADM-1, ADM-2 ----------

    [Fact]
    public async Task ADM_2_a_publish_replay_grows_before_it_loads_and_a_refused_growth_changes_nothing()
    {
        // A published version larger than R(0) (the replay's pre-dispatch measure finds no open draft: size 0).
        var (id, templateTag) = await kit.TemplateAsync("Big", null, [.. Large(20), Field("req", 20)]);
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        var key = NewKey();
        using var first = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag, key);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var body = await first.Content.ReadAsStringAsync(Ct);
        var audits = await AuditsAsync("template.published");

        var holders = await FillAsync(leave: (1L << 20) + 64 * 1024); // R(0) fits; growing to R(S) does not
        using (var refused = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag, key))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.NotNull(refused.Headers.RetryAfter);
        }

        holders.ForEach(static h => h.Dispose());
        Assert.Equal((audits, 2L), (await AuditsAsync("template.published"),
            await Admin.ScalarAsync<long>(kit.Db, "SELECT version FROM templates.template_versions WHERE id = $1", draftId)));
        using var replay = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag, key);
        Assert.Equal((HttpStatusCode.OK, body), (replay.StatusCode, await replay.Content.ReadAsStringAsync(Ct)));
        Assert.All(kit.Probe.Materializations, static m => Assert.True(m.Covered, $"{m}"));
    }

    [Fact]
    public async Task AUZ_1_viewers_non_members_other_tenants_and_anonymous_callers_change_nothing()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        var counts = await CountsAsync();
        var viewer = await kit.MemberAsync("viewer");
        var (stranger, strangerWorkspace) = await kit.OtherWorkspaceAsync();
        var anonymous = await SessionBrowser.OpenAsync(kit.Host);
        await anonymous.RefreshCsrfAsync();
        var bytes = kit.Gate.Snapshot("templates").Bytes;

        foreach (var (browser, workspace, status) in new[]
        {
            (viewer.Browser, kit.WorkspaceId, HttpStatusCode.Forbidden),
            (stranger.Browser, kit.WorkspaceId, HttpStatusCode.NotFound),
            (stranger.Browser, strangerWorkspace, HttpStatusCode.NotFound),
            (anonymous, kit.WorkspaceId, HttpStatusCode.Unauthorized),
        })
        {
            var before = kit.Probe.Measures;
            using (var publish = await kit.PublishAsync(browser, id, draftTag, templateTag, workspaceId: workspace)) { Assert.Equal(status, publish.StatusCode); }
            using (var archive = await kit.ArchiveAsync(browser, id, templateTag, workspaceId: workspace)) { Assert.Equal(status, archive.StatusCode); }
            using (var duplicate = await kit.DuplicateAsync(browser, id, workspaceId: workspace)) { Assert.Equal(status, duplicate.StatusCode); }
            if (workspace == kit.WorkspaceId)
            {
                // DUP-8: refused by the metadata query's authorizer before its size statement, so before any reservation (a
                // stranger in their own workspace is authorized there; the foreign id is then simply not visible: 404).
                Assert.Equal(before, kit.Probe.Measures);
            }
        }

        foreach (var (route, headers) in new[]
        {
            ("duplicate", new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() }),
            ("archive", new Dictionary<string, string> { ["Idempotency-Key"] = NewKey(), ["If-Match"] = templateTag }),
            ("draft/publish", new Dictionary<string, string> { ["Idempotency-Key"] = NewKey(), ["If-Match"] = draftTag, ["X-Template-If-Match"] = templateTag }),
        })
        {
            using var noCsrf = await kit.Owner.Browser.SendAsync(HttpMethod.Post, $"{kit.Path()}/{id:D}/{route}", null, headers: headers, withCsrf: false);
            Assert.Equal("CSRF_INVALID", await CodeAsync(noCsrf));
        }

        Assert.Equal(counts, await CountsAsync());
        Assert.Equal(bytes, kit.Gate.Snapshot("templates").Bytes);
    }

    [Fact]
    public async Task ADM_1_publish_and_duplicate_are_gated_and_archive_is_not()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        // The whole budget M (600 MiB) held by five synthetic principals in five workspaces (each within its own caps): a new
        // reservation can only wait out its bounded wait and get 503.
        var holders = new List<DocRelay.BuildingBlocks.Application.Admission.IAdmissionReservation>();
        for (var i = 0; i < 5; i++)
        {
            holders.Add(await kit.HoldAsync(120L << 20));
        }

        var lookups = kit.Probe.Lookups;
        using (var publish = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, publish.StatusCode);
            Assert.NotNull(publish.Headers.RetryAfter);
        }

        using (var duplicate = await kit.DuplicateAsync(kit.Owner.Browser, id))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, duplicate.StatusCode);
        }

        Assert.Equal("draft", await Admin.ScalarAsync<string>(kit.Db, "SELECT status FROM templates.template_versions WHERE template_id = $1", id));
        Assert.Equal(lookups + 2, kit.Probe.Lookups); // both ran the preliminary lookup (OD-T02-17)
        using var archive = await kit.ArchiveAsync(kit.Owner.Browser, id, templateTag);
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        Assert.Equal(lookups + 2, kit.Probe.Lookups); // archive is not gated
        foreach (var holder in holders)
        {
            holder.Dispose();
        }
    }

    [Fact]
    public async Task RL_1_each_new_route_has_its_own_limit_which_refuses_before_any_lookup_or_admission()
    {
        var settings = new Dictionary<string, string?>();
        foreach (var operation in new[] { "PublishTemplate", "ArchiveTemplate", "DuplicateTemplate" })
        {
            settings[$"Templates:RateLimits:{operation}:PermitLimit"] = "1";
            settings[$"Templates:RateLimits:{operation}:WindowSeconds"] = "3600";
        }

        await using var limited = await TemplateTestKit.CreateAsync(fixture, nameof(RL_1_each_new_route_has_its_own_limit_which_refuses_before_any_lookup_or_admission),
            settings, probe: true);
        var (id, templateTag) = await limited.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await limited.DraftAsync(id);
        using (var copy = await limited.DuplicateAsync(limited.Owner.Browser, id)) { Assert.Equal(HttpStatusCode.Created, copy.StatusCode); }
        using (var published = await limited.PublishAsync(limited.Owner.Browser, id, draftTag, templateTag)) { Assert.Equal(HttpStatusCode.OK, published.StatusCode); }
        using (var archived = await limited.ArchiveAsync(limited.Owner.Browser, id, await limited.TemplateTagAsync(id))) { Assert.Equal(HttpStatusCode.OK, archived.StatusCode); }

        var lookups = limited.Probe.Lookups;
        foreach (var call in new Func<Task<HttpResponseMessage>>[]
        {
            () => limited.DuplicateAsync(limited.Owner.Browser, id),
            () => limited.PublishAsync(limited.Owner.Browser, id, draftTag, templateTag),
            () => limited.ArchiveAsync(limited.Owner.Browser, id, templateTag),
        })
        {
            using var refused = await call();
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.NotNull(refused.Headers.RetryAfter);
        }

        Assert.Equal(lookups, limited.Probe.Lookups);
    }

    // ---------- helpers ----------

    /// <summary>
    /// Holds the templates budget M (600 MiB in the test settings) except <paramref name="leave"/> bytes, in reservations of
    /// at most 100 MiB by distinct synthetic principals and workspaces (each within its own caps).
    /// </summary>
    private async Task<List<DocRelay.BuildingBlocks.Application.Admission.IAdmissionReservation>> FillAsync(long leave)
    {
        var holders = new List<DocRelay.BuildingBlocks.Application.Admission.IAdmissionReservation>();
        var free = (600L << 20) - kit.Gate.Snapshot("templates").Bytes - leave;
        while (free > 0)
        {
            var bytes = Math.Min(free, 100L << 20);
            holders.Add(await kit.HoldAsync(bytes));
            free -= bytes;
        }

        return holders;
    }

    private static string Optional(string key, int position) =>
        "{\"fieldKey\":" + JsonSerializer.Serialize(key) + ",\"label\":\"Optional\",\"isRequired\":false,\"position\":"
        + position.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"type\":\"date\",\"config\":{\"schemaVersion\":1}}";

    /// <summary>A syntactically valid strong tag of the given kind for a counter the resource does not have.</summary>
    private static string TemplateTagFor(string kind, Guid id, long version) =>
        DocRelay.BuildingBlocks.Application.Concurrency.EntityTag.For(kind, id, DocRelay.BuildingBlocks.Application.Security.ActorAudience.Business, "v1", version);

    private Task<long> AuditsAsync(string action) =>
        Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1 AND payload->>'action' = $2", kit.WorkspaceId, action);

    private Task<string> VersionsAsync(Guid template) => Admin.ScalarAsync<string>(kit.Db, """
        SELECT coalesce(string_agg(row_to_json(v)::text, ';' ORDER BY v.revision), '') FROM templates.template_versions v WHERE v.template_id = $1
        """, template);

    private Task<string> SourceStateAsync(Guid template) => Admin.ScalarAsync<string>(kit.Db, """
        SELECT row_to_json(t)::text || '|' || (SELECT coalesce(string_agg(row_to_json(v)::text, ';' ORDER BY v.revision), '') FROM templates.template_versions v WHERE v.template_id = t.id)
               || '|' || (SELECT coalesce(string_agg(row_to_json(f)::text, ';' ORDER BY f.id), '') FROM templates.template_fields f
                          JOIN templates.template_versions v ON v.id = f.template_version_id WHERE v.template_id = t.id)
        FROM templates.templates t WHERE t.id = $1
        """, template);

    /// <summary>The latest revision's stored field values without ids: key, label, help, type, required, position, config (jsonb and text), configuration version.</summary>
    private Task<string> FieldValuesAsync(Guid template) => Admin.ScalarAsync<string>(kit.Db, """
        SELECT coalesce(string_agg(concat_ws('|', f.field_key, f.label, f.help_text, f.type, f.is_required, f.position, f.config::text, v.configuration_version), ';' ORDER BY f.position), '')
        FROM templates.template_fields f JOIN templates.template_versions v ON v.id = f.template_version_id
        WHERE v.id = (SELECT x.id FROM templates.template_versions x WHERE x.template_id = $1 ORDER BY x.revision DESC LIMIT 1)
        """, template);

    private Task<string> CountsAsync() => Admin.ScalarAsync<string>(kit.Db, """
        SELECT (SELECT count(*) FROM templates.templates) || '/' || (SELECT count(*) FROM templates.template_versions) || '/' || (SELECT count(*) FROM templates.template_fields)
        """);

    private async Task AssertStillDraftAsync(Guid id, string draftTag, string templateTag)
    {
        Assert.Equal(templateTag, await kit.TemplateTagAsync(id));
        var (_, tag, _) = await kit.DraftAsync(id);
        Assert.Equal(draftTag, tag);
    }
}
