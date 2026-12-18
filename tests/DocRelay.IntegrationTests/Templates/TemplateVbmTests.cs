using System.Net;
using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Templates.TemplateTestKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// Verify-before-materialize (design §21.4.3, ADR-021-independent; rows VBM-1 to VBM-7, VBM-9, GROW-429, PER-2b and the
/// emission-pass rule of §21.4.4) on real PostgreSQL through the real pipeline, with the materialization probe: every
/// conditioned load is recorded with the emitted size of the rows it materialized and the reservation held at that instant.
/// Test-scaled read reservations (<see cref="ScaledReads"/>) make valid ~200 KB versions need near-R_max reservations.
/// Parked holders are reservations taken by the test for synthetic principals and workspaces.
/// </summary>
public sealed class TemplateVbmTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private const long Budget = 600 * MiB;
    private TemplateTestKit kit = null!;

    public async ValueTask InitializeAsync() => kit = await TemplateTestKit.CreateAsync(fixture, nameof(TemplateVbmTests), ScaledReads(), probe: true);

    public ValueTask DisposeAsync() => kit.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IReadOnlyList<Materialization> Since(int start) => [.. kit.Probe.Materializations.Skip(start)];

    [Fact]
    public async Task VBM_1_growth_after_a_change_is_covered_before_any_row_is_materialized()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        var start = kit.Probe.Materializations.Count;
        var parked = kit.Probe.Park(ProbePoint.BeforeLoad);
        var reader = kit.GetDraftAsync(kit.Owner.Browser, id);
        await parked.Reached.WaitAsync(Ct);

        var writer = await kit.MemberAsync("admin");
        using (var grown = await kit.ReplaceAsync(writer.Browser, id, FieldsBody(Large(100)), draftTag))
        {
            Assert.Equal(HttpStatusCode.OK, grown.StatusCode);
        }

        parked.Release();
        using var response = await reader;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Equal(("2", 100), (body.GetProperty("version").GetString(), body.GetProperty("fields").GetArrayLength()));

        var loads = Since(start);
        Assert.All(loads, static m => Assert.True(m.Covered, $"materialized {m.MaterializedSize} bytes under a reservation of {m.ReservationBytes}"));
        Assert.Equal(1, loads.Count(static m => m.ZeroRows));
        Assert.Contains(loads, static m => m.MaterializedSize > 200_000);
        await QuiescentAsync();
    }

    [Fact]
    public async Task VBM_2_under_saturation_nothing_new_is_materialized_and_a_retry_succeeds_once_capacity_returns()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        var readers = new[] { kit.Owner, await kit.MemberAsync("member"), await kit.MemberAsync("member") };
        var start = kit.Probe.Materializations.Count;
        var parked = kit.Probe.Park(ProbePoint.BeforeLoad, count: 3);
        var pending = readers.Select(r => kit.GetDraftAsync(r.Browser, id)).ToList();
        await parked.Reached.WaitAsync(Ct);

        var writer = await kit.MemberAsync("admin");
        using (var grown = await kit.ReplaceAsync(writer.Browser, id, FieldsBody(Large(100)), draftTag))
        {
            Assert.Equal(HttpStatusCode.OK, grown.StatusCode);
        }

        var holders = await FillAsync(leave: MiB / 2);
        parked.Release();
        foreach (var task in pending)
        {
            using var response = await task;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(2), response.Headers.RetryAfter?.Delta);
        }

        Assert.DoesNotContain(Since(start), static m => !m.ZeroRows); // 0 bytes of the newer version materialized
        Assert.True(kit.Probe.MaxBytes <= Budget, $"reserved {kit.Probe.MaxBytes} > M");

        holders[0].Dispose(); // 100 MiB + 0.5 MiB free: still below the grown version's reservation (about 107 MiB)
        holders[1].Dispose();
        using (var retry = await kit.GetDraftAsync(readers[0].Browser, id))
        {
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        }

        Assert.All(Since(start), static m => Assert.True(m.Covered));
        foreach (var holder in holders)
        {
            holder.Dispose();
        }

        await QuiescentAsync();
    }

    [Fact]
    public async Task VBM_3_a_counter_that_keeps_changing_gives_503_after_K_without_materializing()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, _, _) = await kit.DraftAsync(id);
        var start = kit.Probe.Materializations.Count;
        kit.Probe.On(ProbePoint.BeforeLoad, async (_, _) =>
            await Admin.ExecAsync(kit.Db, "UPDATE templates.template_versions SET version = version + 1 WHERE id = $1", draftId));
        using var response = await kit.GetDraftAsync(kit.Owner.Browser, id);
        kit.Probe.Off(ProbePoint.BeforeLoad);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var loads = Since(start);
        Assert.Equal(3, loads.Count); // K = 3 conditioned loads
        Assert.All(loads, static m => Assert.True(m.ZeroRows));
        await QuiescentAsync();
    }

    [Fact]
    public async Task VBM_4_a_larger_source_published_meanwhile_is_refused_while_full_then_copied()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        var templateTag = ETag(view);
        var key = NewKey();
        var start = kit.Probe.Materializations.Count;
        // Parked after the endpoint's metadata query (its own short transaction, committed), before the handler locks the template.
        var parked = kit.Probe.Park(ProbePoint.AfterMeasure);
        var request = kit.CreateDraftAsync(kit.Owner.Browser, id, templateTag, key);
        await parked.Reached.WaitAsync(Ct);

        var larger = await TemplateFixtures.SeedVersionAsync(kit.Db, kit.WorkspaceId, id, 2, published: false);
        await SeedLargeFieldsAsync(larger, 100);
        await TemplateFixtures.PromoteAsync(kit.Db, id, larger); // T03: fields before promotion (field-write guard)
        var holders = await FillAsync(leave: MiB / 2);
        parked.Release();
        using (var refused = await request)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        }

        Assert.DoesNotContain(Since(start), static m => !m.ZeroRows);
        Assert.Equal(0, await DraftCountAsync(id));
        Assert.Equal(0, await ReceiptCountAsync());
        foreach (var holder in holders)
        {
            holder.Dispose();
        }

        using var created = await kit.CreateDraftAsync(kit.Owner.Browser, id, templateTag, key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await JsonAsync(created);
        Assert.Equal((3, 100), (body.GetProperty("revision").GetInt32(), body.GetProperty("fields").GetArrayLength()));
        Assert.All(Since(start), static m => Assert.True(m.Covered));
        await QuiescentAsync();
    }

    [Fact]
    public async Task VBM_5_a_replay_of_a_grown_draft_is_refused_while_full_and_replays_the_current_state_later()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        var templateTag = ETag(view);
        var key = NewKey();
        Guid created;
        string createdTag;
        using (var first = await kit.CreateDraftAsync(kit.Owner.Browser, id, templateTag, key))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            created = (await JsonAsync(first)).GetProperty("id").GetGuid();
            createdTag = ETag(first);
        }

        using (var grown = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Large(100)), createdTag))
        {
            Assert.Equal(HttpStatusCode.OK, grown.StatusCode);
        }

        var receipt = await ReceiptAsync();
        var start = kit.Probe.Materializations.Count;
        var holders = await FillAsync(leave: MiB / 2);
        using (var refused = await kit.CreateDraftAsync(kit.Owner.Browser, id, templateTag, key))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        }

        Assert.DoesNotContain(Since(start), static m => !m.ZeroRows);
        Assert.Equal(receipt, await ReceiptAsync()); // the receipt is untouched
        foreach (var holder in holders)
        {
            holder.Dispose();
        }

        using var replay = await kit.CreateDraftAsync(kit.Owner.Browser, id, templateTag, key);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        var body = await JsonAsync(replay);
        Assert.Equal((created, 100), (body.GetProperty("id").GetGuid(), body.GetProperty("fields").GetArrayLength()));
        Assert.All(Since(start), static m => Assert.True(m.Covered));
        await QuiescentAsync();
    }

    [Fact]
    public async Task VBM_6_a_change_before_verification_is_reloaded_and_a_change_between_the_passes_aborts()
    {
        var (id, versions) = await PublishedVersionsAsync(2);
        // Before the verification pass: the item's load runs the VBM loop and the page is a 200.
        var bumped = 0;
        kit.Probe.On(ProbePoint.BeforeLoad, async (versionId, _) =>
        {
            if (versionId == versions[0] && Interlocked.Exchange(ref bumped, 1) == 0)
            {
                await Admin.ExecAsync(kit.Db, "UPDATE templates.template_versions SET version = version + 1 WHERE id = $1", versionId);
            }
        });
        using (var page = await kit.ListVersionsAsync(kit.Owner.Browser, id))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Equal(2, (await JsonAsync(page)).GetProperty("items").GetArrayLength());
        }

        // Between the passes: the verification pass loads both items; the emission pass's first load sees a new counter.
        var loads = 0;
        var start = kit.Probe.Materializations.Count;
        kit.Probe.On(ProbePoint.BeforeLoad, async (versionId, _) =>
        {
            if (Interlocked.Increment(ref loads) == 3)
            {
                await Admin.ExecAsync(kit.Db, "UPDATE templates.template_versions SET version = version + 1 WHERE id = $1", versionId);
            }
        });
        var aborted = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var response = await kit.ListVersionsAsync(kit.Owner.Browser, id);
            await response.Content.ReadAsByteArrayAsync(Ct); // headers were sent; the body ends without a well-formed page
        });
        Assert.IsNotType<Xunit.Sdk.XunitException>(aborted);
        kit.Probe.Off(ProbePoint.BeforeLoad);
        var emitted = Since(start);
        Assert.Equal(3, emitted.Count); // two verified loads, one zero-row emission load, no re-measure
        Assert.True(emitted[2].ZeroRows);
        Assert.All(emitted, static m => Assert.True(m.Covered));
        await QuiescentAsync();
    }

    [Fact]
    public async Task VBM_7_a_version_above_S_max_is_a_500_without_materializing()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        using (var grown = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Large(100, unit: "ş")), draftTag))
        {
            Assert.Equal(HttpStatusCode.OK, grown.StatusCode); // writes are bounded by C-9, not by S_max
        }

        var start = kit.Probe.Materializations.Count;
        foreach (var read in new Func<Task<HttpResponseMessage>>[] { () => kit.GetDraftAsync(kit.Owner.Browser, id), () => kit.GetVersionAsync(kit.Owner.Browser, id, draftId) })
        {
            using var response = await read();
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain("fieldKey", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Empty(Since(start));
        await QuiescentAsync();
    }

    [Fact]
    public async Task VBM_7b_growth_past_S_max_after_verification_is_a_500_from_the_loader_without_materializing()
    {
        // The measure handler's S_max check passed on the small version; the loader's own check must refuse the re-measured one.
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        var start = kit.Probe.Materializations.Count;
        var parked = kit.Probe.Park(ProbePoint.BeforeLoad);
        var reader = kit.GetDraftAsync(kit.Owner.Browser, id);
        await parked.Reached.WaitAsync(Ct);

        var writer = await kit.MemberAsync("admin");
        using (var grown = await kit.ReplaceAsync(writer.Browser, id, FieldsBody(Large(100, unit: "ş")), draftTag))
        {
            Assert.Equal(HttpStatusCode.OK, grown.StatusCode);
        }

        parked.Release();
        using (var response = await reader)
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain("fieldKey", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.All(Since(start), static m => Assert.True(m.ZeroRows, $"materialized {m.MaterializedSize} bytes past S_max"));
        await QuiescentAsync();
    }

    [Fact]
    public async Task VBM_11_bytes_read_at_every_row_stay_within_the_measured_size()
    {
        // Code review M-3 (§21.7): the reader-level probe counts every text value of every row the conditioned load returns;
        // a column repeated per joined row (the version's description) must not escape the measured size.
        var description = new string('ş', 2000);
        var (id, _) = await kit.TemplateAsync("T", description, Large(100, help: 10));
        var start = kit.Probe.Materializations.Count;
        using (var draft = await kit.GetDraftAsync(kit.Owner.Browser, id))
        {
            Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        }

        var load = Assert.Single(Since(start), static m => !m.ZeroRows);
        Assert.Equal(100, load.Rows);
        Assert.True(load.RowBytes > 0, "the reader probe saw nothing");
        Assert.True(load.Covered, $"read {load.RowBytes} bytes over {load.Rows} rows for a measured size of {load.MaterializedSize}");
        await QuiescentAsync();
    }

    [Fact]
    public async Task PAGE_SMAX_a_stored_fault_on_the_next_page_does_not_fail_this_page()
    {
        // Code review Minor 1 (§21.6): the look-ahead row decides only nextCursor; its size is the next page's business.
        var (id, _) = await kit.TemplateAsync("T", null, Large(100, help: 10));
        var (first, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, first);
        for (var i = 0; i < 2; i++)
        {
            using var view = await kit.GetAsync(kit.Owner.Browser, id);
            using var created = await kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(view));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            await kit.PublishDraftAsync(id, (await JsonAsync(created)).GetProperty("id").GetGuid());
        }

        await Admin.ExecAsync(kit.Db, "UPDATE templates.template_fields SET help_text = repeat('ş', 2000) WHERE template_version_id = $1", first);
        using (var page = await kit.ListVersionsAsync(kit.Owner.Browser, id, "?limit=2"))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var body = await JsonAsync(page);
            Assert.Equal(2, body.GetProperty("items").GetArrayLength());
            Assert.Equal(System.Text.Json.JsonValueKind.String, body.GetProperty("nextCursor").ValueKind);
        }

        using (var all = await kit.ListVersionsAsync(kit.Owner.Browser, id, "?limit=3"))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, all.StatusCode); // the faulty version itself is on this page
        }

        await QuiescentAsync();
    }

    [Fact]
    public async Task PRE_D_createTemplateDraft_precedence_404_412_409_before_a_stored_fault_and_keys_by_the_authorized_workspace()
    {
        // Code review Minor 2 (§21.6, §22.4.1).
        var (id, _) = await kit.TemplateAsync("T", null, Large(100, help: 10));
        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        await Admin.ExecAsync(kit.Db, "UPDATE templates.template_fields SET help_text = repeat('ş', 2000) WHERE template_version_id = $1", draftId);
        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        using (var stale = await kit.CreateDraftAsync(kit.Owner.Browser, id, "\"stale\""))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode); // 412 before the source's stored fault
        }

        using (var unknown = await kit.CreateDraftAsync(kit.Owner.Browser, Guid.CreateVersion7(), ETag(view)))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode); // 404 (member, unknown template)
        }

        // 409 before the 500: an open draft exists (seeded directly; the API cannot copy the faulty source).
        var open = await TemplateFixtures.SeedVersionAsync(kit.Db, kit.WorkspaceId, id, 2, published: false);
        using (var conflict = await kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(view)))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        }

        await Admin.ExecAsync(kit.Db, "DELETE FROM templates.template_versions WHERE id = $1", open);
        using (var fault = await kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(view)))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, fault.StatusCode);
        }

        Assert.Equal(0, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.template_versions WHERE template_id = $1 AND status = 'draft'", id));

        // U full: a non-member gets its 404 without waiting on U; a member whose template has no published version is
        // charged to the workspace the authorized metadata query confirmed (409), not to its lookup key (U → 503).
        var holders = new[] { await kit.HoldAsync(120 * MiB, "u1", AccountingKey.Unattributed), await kit.HoldAsync(120 * MiB, "u2", AccountingKey.Unattributed) };
        try
        {
            var outsider = await kit.Workspaces.SignedInUserAsync(kit.Host);
            using (var notMember = await kit.CreateDraftAsync(outsider.Browser, id, ETag(view)))
            {
                Assert.Equal(HttpStatusCode.NotFound, notMember.StatusCode);
            }

            var (unpublished, _) = await kit.TemplateAsync("U", null, Field("a", 0));
            using var unpublishedView = await kit.GetAsync(kit.Owner.Browser, unpublished);
            kit.Probe.LookupOverride = static _ => MembershipLookupResult.NotMember;
            using (var conflict = await kit.CreateDraftAsync(kit.Owner.Browser, unpublished, ETag(unpublishedView)))
            {
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            }
        }
        finally
        {
            kit.Probe.LookupOverride = null;
            Array.ForEach(holders, static h => h.Dispose());
        }

        await QuiescentAsync();
    }

    [Fact]
    public async Task GROW_429_growth_refusals_own_cap_429_full_503_and_behind_a_waiter_503()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        var writer = await kit.MemberAsync("admin");

        // (1) Own principal cap: the reader's principal already holds bytes elsewhere.
        var parked = kit.Probe.Park(ProbePoint.BeforeLoad);
        var reader = kit.GetDraftAsync(kit.Owner.Browser, id);
        await parked.Reached.WaitAsync(Ct);
        var principal = Assert.Single(kit.Gate.Snapshot("templates").PrincipalBytes).Key;
        using (var grown = await kit.ReplaceAsync(writer.Browser, id, FieldsBody(Large(100)), draftTag))
        {
            Assert.Equal(HttpStatusCode.OK, grown.StatusCode);
            draftTag = ETag(grown);
        }

        using (var own = await kit.HoldAsync(100 * MiB, principal))
        {
            parked.Release();
            using var response = await reader;
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(2), response.Headers.RetryAfter?.Delta);
        }

        // (2) M full: 503 (also VBM-2).
        var holders = await FillAsync(leave: MiB / 2);
        using (var full = await kit.GetDraftAsync(kit.Owner.Browser, id))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, full.StatusCode);
        }

        foreach (var holder in holders)
        {
            holder.Dispose();
        }

        // (3) Enough free bytes, but a waiter is queued: growth never passes it.
        using (var replaced = await kit.ReplaceAsync(writer.Browser, id, FieldsBody(Field("a", 0)), draftTag))
        {
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
            draftTag = ETag(replaced);
        }

        parked = kit.Probe.Park(ProbePoint.BeforeLoad);
        reader = kit.GetDraftAsync(kit.Owner.Browser, id);
        await parked.Reached.WaitAsync(Ct);
        using (var grown = await kit.ReplaceAsync(writer.Browser, id, FieldsBody(Large(100)), draftTag))
        {
            Assert.Equal(HttpStatusCode.OK, grown.StatusCode);
        }

        holders = await FillAsync(leave: 110 * MiB); // the growth (about 107 MiB) fits
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Probe.OnChanged = s =>
        {
            if (s.ByteWaiters > 0)
            {
                waiting.TrySetResult();
            }
        };
        var waiter = kit.Host.Services.GetRequiredService<IResourceAdmission>().AcquireAsync(
            new AdmissionRequest("templates", "queued-waiter", AccountingKey.Workspace(Guid.NewGuid()), 112 * MiB), Ct).AsTask();
        await waiting.Task.WaitAsync(Ct);
        kit.Probe.OnChanged = null;
        parked.Release();
        using (var behind = await reader)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, behind.StatusCode);
        }

        var (outcome, late) = await waiter;
        late?.Dispose();
        Assert.Equal(AdmissionOutcome.TimedOut, outcome);
        foreach (var holder in holders)
        {
            holder.Dispose();
        }

        await QuiescentAsync();
    }

    [Fact]
    public async Task PER_2b_page_faults_are_statuses_before_any_byte()
    {
        var (id, versions) = await PublishedVersionsAsync(3);
        foreach (var faulted in new[] { versions[0], versions[2] }) // the first item and a later item
        {
            await Admin.ExecAsync(kit.Db, "UPDATE templates.template_fields SET config = '{\"schemaVersion\":9}'::jsonb WHERE template_version_id = $1", faulted);
            using var response = await kit.ListVersionsAsync(kit.Owner.Browser, id);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain("\"items\"", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            await Admin.ExecAsync(kit.Db, "UPDATE templates.template_fields SET config = '{\"schemaVersion\":1}'::jsonb WHERE template_version_id = $1", faulted);
        }

        // Revocation between the passes: the verification pass succeeds, the emission pass's authorizer refuses: abort.
        var member = await kit.MemberAsync("member");
        var loads = 0;
        kit.Probe.On(ProbePoint.BeforeLoad, async (_, _) =>
        {
            if (Interlocked.Increment(ref loads) == 4)
            {
                await Admin.ExecAsync(kit.Db, "UPDATE workspace.memberships SET status = 'removed' WHERE user_id = $1", member.UserId);
            }
        });
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var response = await kit.ListVersionsAsync(member.Browser, id);
            await response.Content.ReadAsByteArrayAsync(Ct);
        });
        kit.Probe.Off(ProbePoint.BeforeLoad);
        await QuiescentAsync();
    }

    // ---------- helpers ----------

    /// <summary>Fills M with parked holders (distinct synthetic principals and workspaces) until <paramref name="leave"/> bytes are free.</summary>
    private async Task<List<IAdmissionReservation>> FillAsync(long leave)
    {
        var holders = new List<IAdmissionReservation>();
        while (Budget - kit.Gate.Snapshot("templates").Bytes - leave is var free && free > 0)
        {
            holders.Add(await kit.HoldAsync(Math.Min(free, 100 * MiB)));
        }

        return holders;
    }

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
        var s = kit.Gate.Snapshot("templates");
        Assert.Equal((0L, 0, 0, 0, 0), (s.Bytes, s.Slots, s.MetadataSlots, s.PrincipalEntries, s.WorkspaceEntries)); // maps empty
    }

    private async Task<(Guid Id, Guid[] Versions)> PublishedVersionsAsync(int count)
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0), Field("b", 1));
        var versions = new List<Guid>();
        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        versions.Add(draftId);
        for (var i = 1; i < count; i++)
        {
            using var view = await kit.GetAsync(kit.Owner.Browser, id);
            using var created = await kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(view));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var next = (await JsonAsync(created)).GetProperty("id").GetGuid();
            await kit.PublishDraftAsync(id, next);
            versions.Add(next);
        }

        // The page is newest first.
        versions.Reverse();
        return (id, [.. versions]);
    }

    private Task SeedLargeFieldsAsync(Guid versionId, int count) => Admin.ExecAsync(kit.Db, """
        INSERT INTO templates.template_fields (id, workspace_id, template_version_id, field_key, label, help_text, type, is_required, position, config, created_at)
        SELECT gen_random_uuid(), $1, $2, 'g' || i, repeat('L', 160), repeat('a', 2000), 'date', false, i, '{"schemaVersion":1}'::jsonb, now()
        FROM generate_series(0, $3 - 1) AS i
        """, kit.WorkspaceId, versionId, count);

    private Task<long> DraftCountAsync(Guid templateId) =>
        Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.template_versions WHERE template_id = $1 AND status = 'draft'", templateId);

    private Task<long> ReceiptCountAsync() => Admin.ScalarAsync<long>(kit.Db,
        "SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1 AND operation = 'CreateTemplateDraft'", kit.WorkspaceId);

    private Task<string> ReceiptAsync() => Admin.ScalarAsync<string>(kit.Db,
        "SELECT string_agg(md5(r::text), ',') FROM messaging.idempotency_requests r WHERE workspace_id = $1 AND operation = 'CreateTemplateDraft'", kit.WorkspaceId);
}
