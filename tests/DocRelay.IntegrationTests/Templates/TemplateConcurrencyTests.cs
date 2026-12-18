using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Templates.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DocRelay.IntegrationTests.Templates.TemplateLocks;
using static DocRelay.IntegrationTests.Templates.TemplateTestKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T02 concurrency, race, rollback and timeout rows (design §8, §12.2, §21.6, §21.7): CNC-1 to CNC-7, RBK-1, RBK-2, REP-L,
/// PRE-TO, VBM-8 and VBM-1C. Every wait is observed (probe hooks, <c>pg_stat_activity</c>, <c>pg_blocking_pids</c>), never
/// assumed from timing. The API runs as <c>docrelay_app</c>/<c>docrelay_control</c> on PostgreSQL 17.8.
/// </summary>
public sealed class TemplateConcurrencyTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private readonly Commands _commands = new();
    private TemplateTestKit kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => kit = await TemplateTestKit.CreateAsync(fixture, nameof(TemplateConcurrencyTests), null,
        services => services.ConfigureDbContext<TemplatesDbContext>(o => o.AddInterceptors(_commands)), probe: true);

    public ValueTask DisposeAsync() => kit.DisposeAsync();

    [Fact]
    public async Task CNC_1_two_replaces_with_one_tag_one_200_one_412_no_deadlock()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, tag, _) = await kit.DraftAsync(id);
        var parked = kit.Probe.Park(ProbePoint.BeforeWrite);
        var first = kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("b", 0)), tag);
        await parked.Reached.WaitAsync(Ct);
        var other = await kit.MemberAsync("member");
        var second = kit.ReplaceAsync(other.Browser, id, FieldsBody(Field("c", 0)), tag);
        await BlockedAppPidAsync(kit.Db); // waiting on the template lock the first holds
        parked.Release();
        using var a = await first;
        using var b = await second;
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.PreconditionFailed), (a.StatusCode, b.StatusCode));
        Assert.DoesNotContain(kit.Workspaces.Session.Logs.Events, static e => e.Level >= LogLevel.Error);
        await QuiescentAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CNC_2_replace_and_metadata_update_both_take_effect_in_either_order(bool replaceFirst)
    {
        var (id, templateTag) = await kit.TemplateAsync("Old", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        var parked = kit.Probe.Park(ProbePoint.BeforeWrite);
        var member = await kit.MemberAsync("member");
        Task<HttpResponseMessage> Replace() => kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("z", 0)), draftTag);
        Task<HttpResponseMessage> Rename() => kit.PatchAsync(member.Browser, id, """{"name":"New"}""", templateTag);
        var first = replaceFirst ? Replace() : Rename();
        await parked.Reached.WaitAsync(Ct);
        var second = replaceFirst ? Rename() : Replace();
        await BlockedAppPidAsync(kit.Db);
        parked.Release();
        using (var a = await first)
        using (var b = await second)
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (a.StatusCode, b.StatusCode));
        }

        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        Assert.Equal("New", (await JsonAsync(view)).GetProperty("name").GetString());
        var (_, _, draft) = await kit.DraftAsync(id);
        Assert.Equal("z", draft.GetProperty("fields")[0].GetProperty("fieldKey").GetString());
    }

    [Fact]
    public async Task CNC_3_concurrent_draft_creation_one_201_one_409_one_draft()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        var parked = kit.Probe.Park(ProbePoint.BeforeWrite);
        var first = kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(view));
        await parked.Reached.WaitAsync(Ct);
        var member = await kit.MemberAsync("member");
        var second = kit.CreateDraftAsync(member.Browser, id, ETag(view));
        await BlockedAppPidAsync(kit.Db);
        parked.Release();
        using var a = await first;
        using var b = await second;
        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Conflict), (a.StatusCode, b.StatusCode));
        Assert.Equal(1, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.template_versions WHERE template_id = $1 AND status = 'draft'", id));
    }

    [Fact]
    public async Task CNC_4_a_same_key_retry_replays_after_a_short_hold_and_is_409_in_progress_after_a_long_one()
    {
        // Short hold: the retry waits on the uncommitted reservation, then replays.
        var key = NewKey();
        var parked = kit.Probe.Park(ProbePoint.BeforeWrite);
        var first = kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, Field("a", 0)), key);
        await parked.Reached.WaitAsync(Ct);
        var retry = kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, Field("a", 0)), key);
        await BlockedAppPidAsync(kit.Db);
        parked.Release();
        using (var a = await first)
        using (var b = await retry)
        {
            Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (a.StatusCode, b.StatusCode));
            Assert.Equal((await JsonAsync(a)).GetProperty("id").GetGuid(), (await JsonAsync(b)).GetProperty("id").GetGuid());
        }

        // Long hold: past the bounded wait the retry is 409 OPERATION_IN_PROGRESS; one template in total.
        key = NewKey();
        parked = kit.Probe.Park(ProbePoint.BeforeWrite);
        first = kit.CreateAsync(kit.Owner.Browser, CreateBody("U", null, Field("a", 0)), key);
        await parked.Reached.WaitAsync(Ct);
        using (var b = await kit.CreateAsync(kit.Owner.Browser, CreateBody("U", null, Field("a", 0)), key))
        {
            Assert.Equal(HttpStatusCode.Conflict, b.StatusCode);
            Assert.Equal("OPERATION_IN_PROGRESS", await CodeAsync(b));
        }

        parked.Release();
        using (var a = await first)
        {
            Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        }

        Assert.Equal(2, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.templates WHERE workspace_id = $1", kit.WorkspaceId));
    }

    [Theory]
    [InlineData("status = 'removed'", HttpStatusCode.NotFound)]
    [InlineData("role = 'viewer'", HttpStatusCode.Forbidden)]
    public async Task CNC_5_a_revocation_committed_while_the_write_waits_in_its_guard_denies_it(string change, HttpStatusCode expected)
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var member = await kit.MemberAsync("member");
        var (_, tag, _) = await kit.DraftAsync(id);
        var before = await StateAsync(id);
        await using var gate = await GateAsync(kit, $"UPDATE workspace.memberships SET {change} WHERE workspace_id = $1 AND user_id = $2",
            kit.WorkspaceId, member.UserId);
        var replace = kit.ReplaceAsync(member.Browser, id, FieldsBody(Field("b", 0)), tag);
        await WaitBlockedByAsync(kit.Db, await BlockedAppPidAsync(kit.Db), await gate.PidAsync()); // past the authorizer, in the guard
        await gate.CommitAsync();
        using var response = await replace;
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(before, await StateAsync(id)); // nothing written
        await QuiescentAsync();
    }

    [Fact]
    public async Task CNC_6_a_draft_published_before_the_lock_is_a_404_and_the_published_fields_stay()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, tag, _) = await kit.DraftAsync(id);
        await using var gate = await GateAsync(kit, "SELECT 1 FROM templates.templates WHERE id = $1 FOR UPDATE", id);
        var replace = kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("b", 0)), tag);
        await WaitBlockedByAsync(kit.Db, await BlockedAppPidAsync(kit.Db), await gate.PidAsync()); // at RS-40
        await gate.ExecAsync("UPDATE templates.template_versions SET status = 'published', published_at = now(), name = (SELECT t.name FROM templates.templates t WHERE t.id = template_id) WHERE id = $1", draftId);
        await gate.ExecAsync("UPDATE templates.templates SET status = 'published', current_published_version_id = $2 WHERE id = $1", id, draftId);
        await gate.CommitAsync();
        using var response = await replace;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("a", await Admin.ScalarAsync<string>(kit.Db, "SELECT string_agg(field_key, ',') FROM templates.template_fields WHERE template_version_id = $1", draftId));
    }

    [Fact]
    public async Task CNC_7_parallel_creates_across_scopes_keep_every_invariant()
    {
        // Four principals, two requests each: within each principal's own bounds (2 slots, 2 reservations above 1 MiB), so
        // every request must be admitted; the shared bounds (S_w, M) are exercised by the concurrency.
        var principals = new[] { kit.Owner, await kit.MemberAsync("member"), await kit.MemberAsync("member"), await kit.MemberAsync("admin") };
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            kit.CreateAsync(principals[i % 4].Browser, CreateBody($"T{i}", null, Field("a", 0), Field("b", 1)))));
        Assert.All(responses, static r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var ids = new HashSet<Guid>();
        foreach (var response in responses)
        {
            ids.Add((await JsonAsync(response)).GetProperty("id").GetGuid());
            response.Dispose();
        }

        Assert.Equal(8, ids.Count);
        Assert.Equal(16, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.template_fields WHERE workspace_id = $1", kit.WorkspaceId));
        Assert.True(kit.Probe.MaxBytes <= 600 * MiB);
        Assert.True(kit.Probe.MaxSlots <= 4); // S_w
        await QuiescentAsync();
    }

    [Theory]
    [InlineData("InsertTemplateAsync")]
    [InlineData("ReplaceFieldsAsync")]
    [InlineData("TouchTemplateAsync")]
    [InlineData("UpdateTemplateAsync")]
    [InlineData("UpdateDraftDescriptionAsync")]
    [InlineData("InsertDraftAsync")]
    public async Task RBK_1_a_fault_at_any_write_step_persists_nothing_and_releases_the_reservation(string step)
    {
        var (id, templateTag) = await kit.TemplateAsync("T", "D", Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        if (step == "InsertDraftAsync")
        {
            await kit.PublishDraftAsync(id, draftId);
            using var view = await kit.GetAsync(kit.Owner.Browser, id);
            templateTag = ETag(view);
        }

        var before = await StateAsync(id);
        var audits = await AuditCountAsync();
        kit.Probe.FailAt = s => s == step;
        using var response = step switch
        {
            "InsertTemplateAsync" => await kit.CreateAsync(kit.Owner.Browser, CreateBody("Other", null, Field("a", 0))),
            "ReplaceFieldsAsync" or "TouchTemplateAsync" => await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("b", 0)), draftTag),
            "UpdateTemplateAsync" => await kit.PatchAsync(kit.Owner.Browser, id, """{"name":"New"}""", templateTag),
            "UpdateDraftDescriptionAsync" => await kit.PatchAsync(kit.Owner.Browser, id, """{"description":"E"}""", templateTag),
            _ => await kit.CreateDraftAsync(kit.Owner.Browser, id, templateTag),
        };
        kit.Probe.FailAt = null;
        Assert.Contains(step, kit.Probe.Steps);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(before, await StateAsync(id));
        Assert.Equal(audits, await AuditCountAsync());
        Assert.Equal(1, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.templates WHERE workspace_id = $1", kit.WorkspaceId));
        await QuiescentAsync();
    }

    [Fact]
    public async Task RBK_2_a_client_abort_before_commit_rolls_back()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, tag, _) = await kit.DraftAsync(id);
        var before = await StateAsync(id);
        var parked = kit.Probe.Park(ProbePoint.BeforeWrite);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var request = kit.Owner.Browser.SendAsync(HttpMethod.Put, $"{kit.Path()}/{id:D}/draft", new RawJson(FieldsBody(Field("b", 0))),
            headers: new Dictionary<string, string> { ["If-Match"] = tag }, cancellation: abort.Token);
        await parked.Reached.WaitAsync(Ct);
        await abort.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        parked.Release();
        await QuiescentAsync();
        Assert.Equal(before, await StateAsync(id));
    }

    [Fact]
    public async Task REP_L_an_identical_retry_waits_for_a_replay_holding_the_receipt_and_replays_too()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        var key = NewKey();
        Guid created;
        using (var first = await kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(view), key))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            created = (await JsonAsync(first)).GetProperty("id").GetGuid();
        }

        var receipt = await ReceiptAsync();
        var parked = kit.Probe.Park(ProbePoint.BeforeLoad, when: v => v == created);
        var replay = kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(view), key);
        await parked.Reached.WaitAsync(Ct);
        var retry = kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(view), key);
        await BlockedAppPidAsync(kit.Db); // the retry waits on the receipt row the replay holds (I-8)
        parked.Release();
        using var a = await replay;
        using var b = await retry;
        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (a.StatusCode, b.StatusCode));
        Assert.Equal((created, created), ((await JsonAsync(a)).GetProperty("id").GetGuid(), (await JsonAsync(b)).GetProperty("id").GetGuid()));
        Assert.Equal(receipt, await ReceiptAsync());
    }

    [Fact]
    public async Task PRE_TO_a_size_statement_past_its_timeout_is_503_with_no_reservation_and_no_error_event()
    {
        var template = await TemplateFixtures.SeedTemplateAsync(kit.Db, kit.WorkspaceId);
        var version = await TemplateFixtures.SeedVersionAsync(kit.Db, kit.WorkspaceId, template, 1, published: false);
        await TemplateFixtures.SeedFieldAsync(kit.Db, kit.WorkspaceId, version, "a", 0);
        await using var gate = await GateAsync(kit, "LOCK TABLE templates.template_versions IN ACCESS EXCLUSIVE MODE");
        var start = kit.Workspaces.Session.Logs.Events.Count;
        using var response = await kit.GetDraftAsync(kit.Owner.Browser, template); // waits until the pinned statement_timeout
        await gate.RollbackAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), response.Headers.RetryAfter?.Delta);
        Assert.Equal(0, kit.Probe.MaxBytes); // no reservation was ever taken
        var errors = kit.Workspaces.Session.Logs.Events.Skip(start).Where(static e => e.Level >= LogLevel.Error).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(static e => $"{e.Category} {e.EventId} {e.Exception?.GetType().Name}")));
    }

    [Fact]
    public async Task DENY_1_a_privilege_denial_is_a_500_logged_once_at_Error_despite_the_Debug_EF_events()
    {
        // Security review N-2: EF's command-error events are Debug for this context; an unexpected failure (here 42501 on the
        // runtime role) still reaches the exception handler, which logs it exactly once at Error.
        var template = await TemplateFixtures.SeedTemplateAsync(kit.Db, kit.WorkspaceId);
        var version = await TemplateFixtures.SeedVersionAsync(kit.Db, kit.WorkspaceId, template, 1, published: false);
        await TemplateFixtures.SeedFieldAsync(kit.Db, kit.WorkspaceId, version, "a", 0);
        await Admin.ExecAsync(kit.Db, "REVOKE SELECT ON templates.template_fields FROM docrelay_app");
        try
        {
            var start = kit.Workspaces.Session.Logs.Events.Count;
            using var response = await kit.GetDraftAsync(kit.Owner.Browser, template);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var errors = kit.Workspaces.Session.Logs.Events.Skip(start).Where(static e => e.Level >= LogLevel.Error).ToList();
            Assert.True(errors.Count == 1, string.Join("\n", errors.Select(static e => $"{e.Category} {e.EventId}")));
        }
        finally
        {
            await Admin.ExecAsync(kit.Db, "GRANT SELECT ON templates.template_fields TO docrelay_app");
        }
    }

    [Fact]
    public async Task DENY_2_an_integrity_fault_is_a_500_logged_once_at_Error_without_content()
    {
        // Owner closeout, decision F: an unexpected integrity fault (23514 from a constraint added out of band) stays observable
        // (exactly one Error event, from the exception handler) and the event carries no template content.
        const string Name = "Deny2 synthetic secret name";
        await Admin.ExecAsync(kit.Db, $"ALTER TABLE templates.templates ADD CONSTRAINT t02_deny2 CHECK (name <> '{Name}') NOT VALID");
        try
        {
            var start = kit.Workspaces.Session.Logs.Events.Count;
            using var response = await kit.CreateAsync(kit.Owner.Browser, CreateBody(Name, null, Field("a", 0)), NewKey());
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var errors = kit.Workspaces.Session.Logs.Events.Skip(start).Where(static e => e.Level >= LogLevel.Error).ToList();
            Assert.True(errors.Count == 1, string.Join("\n", errors.Select(static e => $"{e.Category} {e.EventId}")));
            Assert.All(errors, static e => Assert.DoesNotContain("secret name", e.Message + e.Exception, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("secret name", await response.Content.ReadAsStringAsync(Ct), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await Admin.ExecAsync(kit.Db, "ALTER TABLE templates.templates DROP CONSTRAINT t02_deny2");
        }
    }

    [Fact]
    public async Task DENY_3_a_connection_fault_is_observable_at_Error_and_not_flooded()
    {
        // Owner closeout, decision F: an unexpected connection fault (new connections refused for this database only) is visible at
        // Error (bounded, not one event per retry) and the request fails 5xx; the database is restored afterwards.
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var database = kit.Db.Name;
        await Admin.ExecAsync(kit.Db, $"ALTER DATABASE \"{database}\" CONNECTION LIMIT 0");
        try
        {
            await Admin.ExecAsync(kit.Db, "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND usename IN ('docrelay_app', 'docrelay_control') AND pid <> pg_backend_pid()");
            var start = kit.Workspaces.Session.Logs.Events.Count;
            using var response = await kit.GetDraftAsync(kit.Owner.Browser, id);
            Assert.True((int)response.StatusCode >= 500, $"{(int)response.StatusCode}");
            var errors = kit.Workspaces.Session.Logs.Events.Skip(start).Where(static e => e.Level >= LogLevel.Error).ToList();
            Assert.InRange(errors.Count, 1, 3);
        }
        finally
        {
            await Admin.ExecAsync(kit.Db, $"ALTER DATABASE \"{database}\" CONNECTION LIMIT -1");
        }
    }

    [Fact]
    public async Task VBM_8_a_request_waiting_for_bytes_holds_no_slot_transaction_or_lock()
    {
        var holders = new List<BuildingBlocks.Application.Admission.IAdmissionReservation>();
        while (600 * MiB - kit.Gate.Snapshot("templates").Bytes is var free && free > 0)
        {
            holders.Add(await kit.HoldAsync(Math.Min(free, 100 * MiB)));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Probe.OnChanged = s =>
        {
            if (s.ByteWaiters > 0)
            {
                waiting.TrySetResult();
            }
        };
        var create = kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, Field("a", 0)));
        await waiting.Task.WaitAsync(Ct);
        kit.Probe.OnChanged = null;
        var snapshot = kit.Gate.Snapshot("templates");
        Assert.Equal((0, 0), (snapshot.Slots, snapshot.MetadataSlots));
        Assert.Equal(0, await Admin.ScalarAsync<long>(kit.Db,
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usename = 'docrelay_app' AND xact_start IS NOT NULL"));
        holders[0].Dispose();
        using (var response = await create)
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        foreach (var holder in holders)
        {
            holder.Dispose();
        }

        await QuiescentAsync();
    }

    [Fact]
    public async Task VBM_1C_a_conditioned_load_is_exactly_one_command()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0), Field("b", 1), Field("c", 2));
        _commands.Clear();
        using (var response = await kit.GetDraftAsync(kit.Owner.Browser, id))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var fieldReads = _commands.Where(static c => c.Contains("templates.template_fields", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, fieldReads.Count); // the size statement and the conditioned load, nothing else
        Assert.Single(fieldReads, static c => c.Contains("LEFT JOIN templates.template_fields", StringComparison.Ordinal));
        Assert.DoesNotContain(_commands, static c => c.Contains("FOR UPDATE", StringComparison.Ordinal) || c.Contains("FOR SHARE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VBM_1C_duplicates_conditioned_source_load_is_exactly_one_command_and_never_locks_the_source()
    {
        // T03 (code review Minor-2): the copy's fields, description and name come from one statement (RS-46).
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0), Field("b", 1), Field("c", 2));
        _commands.Clear();
        using (var response = await kit.DuplicateAsync(kit.Owner.Browser, id))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var fieldReads = _commands.Where(static c => c.Contains("templates.template_fields", StringComparison.Ordinal)
            && !c.TrimStart().StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(2, fieldReads.Count); // the size statement and the conditioned load, nothing else
        Assert.Single(fieldReads, static c => c.Contains("JOIN templates.templates t", StringComparison.Ordinal)
            && c.Contains("LEFT JOIN templates.template_fields", StringComparison.Ordinal));
        Assert.DoesNotContain(_commands, static c => c.Contains("FOR UPDATE", StringComparison.Ordinal) || c.Contains("FOR SHARE", StringComparison.Ordinal)
            || c.Contains("FOR NO KEY UPDATE", StringComparison.Ordinal));
    }

    // ---------- helpers ----------

    private async Task QuiescentAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Probe.OnChanged = s =>
        {
            if (s is { Bytes: 0, Slots: 0, ByteWaiters: 0, SlotWaiters: 0 })
            {
                done.TrySetResult();
            }
        };
        if (kit.Gate.Snapshot("templates") is { Bytes: 0, Slots: 0, ByteWaiters: 0, SlotWaiters: 0 })
        {
            done.TrySetResult();
        }

        await done.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        kit.Probe.OnChanged = null;
    }

    private Task<string> StateAsync(Guid templateId) => Admin.ScalarAsync<string>(kit.Db, """
        SELECT concat_ws('|',
            (SELECT concat_ws(',', name, status, version, updated_at, current_published_version_id) FROM templates.templates WHERE id = $1),
            (SELECT string_agg(concat_ws(',', id, status, version, coalesce(description, '-')), ';' ORDER BY revision) FROM templates.template_versions WHERE template_id = $1),
            (SELECT string_agg(concat_ws(',', template_version_id, field_key, position), ';' ORDER BY template_version_id, position)
               FROM templates.template_fields f WHERE f.template_version_id IN (SELECT id FROM templates.template_versions WHERE template_id = $1)))
        """, templateId);

    private Task<long> AuditCountAsync() => Admin.ScalarAsync<long>(kit.Db,
        "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1 AND payload->>'action' LIKE 'template.%'", kit.WorkspaceId);

    private Task<string> ReceiptAsync() => Admin.ScalarAsync<string>(kit.Db,
        "SELECT string_agg(md5(r::text), ',') FROM messaging.idempotency_requests r WHERE workspace_id = $1 AND operation = 'CreateTemplateDraft'", kit.WorkspaceId);

    /// <summary>Command text of every Templates context command (VBM-1C).</summary>
    private sealed class Commands : DbCommandInterceptor, IEnumerable<string>
    {
        private readonly ConcurrentQueue<string> _texts = new();

        public void Clear() => _texts.Clear();

        public IEnumerator<string> GetEnumerator() => _texts.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _texts.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _texts.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
