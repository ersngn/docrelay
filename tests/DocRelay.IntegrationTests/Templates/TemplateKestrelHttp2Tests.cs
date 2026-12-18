using System.Diagnostics;
using System.Net;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using static DocRelay.IntegrationTests.Templates.TemplateKestrelKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T02 transport rows on real Kestrel over HTTP/2 (cleartext, prior knowledge): design §10.7 ("HTTP/1.1 minimum rate …;
/// HTTP/2 deadline only") and ADM-3 ("HTTP/1.1 and HTTP/2"). Independent security review MJ-1 (setting a per-request
/// minimum data rate is not supported on HTTP/2 streams) and MN-2 (the metadata body's own bound). Same server-side
/// criteria as <see cref="TemplateKestrelTests"/>: status, application bytes read, no Warning+ event, pool back to empty.
/// </summary>
public sealed class TemplateKestrelHttp2Tests(PostgresFixture fixture)
{
    private static readonly Dictionary<string, string?> Scaled = new()
    {
        // Test-scaled deadlines (feasibility holds): grace 2 s, 1 MiB/s.
        ["Templates:Admission:DeadlineGrace"] = "00:00:02",
        ["Templates:Admission:MinimumBytesPerSecond"] = "1048576",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task H2_1_every_route_answers_normally_over_HTTP2()
    {
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(H2_1_every_route_answers_normally_over_HTTP2), http2Only: true);
        var start = kit.Host.Logs.Events.Count;
        var (id, templateTag, draftTag) = await TemplateAsync(kit);
        using (var replaced = await kit.Owner.SendAsync(HttpMethod.Put, $"{kit.Path}/{id:D}/draft", Bytes(Maximal()), new Dictionary<string, string> { ["If-Match"] = draftTag }))
        {
            Assert.Equal(HttpVersion.Version20, replaced.Response!.Version);
            var server = await replaced.ServerAsync();
            Assert.True(server.Status == 200, $"{server} client: {await replaced.Response.Content.ReadAsStringAsync(Ct)}");
        }

        using (var draft = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null))
        {
            Assert.Equal(HttpStatusCode.OK, draft.Response!.StatusCode);
            Assert.Equal(100, (await TemplateTestKit.JsonAsync(draft.Response)).GetProperty("fields").GetArrayLength());
        }

        using (var metadata = await kit.Owner.SendAsync(HttpMethod.Patch, $"{kit.Path}/{id:D}", Json(new { name = "Renamed" }),
            new Dictionary<string, string> { ["If-Match"] = templateTag }))
        {
            Assert.Equal(HttpStatusCode.OK, metadata.Response!.StatusCode);
        }

        // createTemplateDraft (201 emission) and listTemplateVersions (the two-pass page) over HTTP/2 (delta security review nit 3).
        var draftId = await Admin.ScalarAsync<Guid>(kit.Host.Db, "SELECT id FROM templates.template_versions WHERE template_id = $1 AND status = 'draft'", id);
        await Admin.ExecAsync(kit.Host.Db, "UPDATE templates.template_versions SET status = 'published', published_at = now(), name = (SELECT t.name FROM templates.templates t WHERE t.id = template_id) WHERE id = $1", draftId);
        await Admin.ExecAsync(kit.Host.Db, "UPDATE templates.templates SET status = 'published', current_published_version_id = $2 WHERE id = $1", id, draftId);
        using (var view = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}", null))
        using (var created = await kit.Owner.SendAsync(HttpMethod.Post, $"{kit.Path}/{id:D}/draft", null,
            new Dictionary<string, string> { ["If-Match"] = view.Response!.Headers.ETag!.ToString(), ["Idempotency-Key"] = Key()["Idempotency-Key"] }))
        {
            Assert.Equal(HttpStatusCode.Created, created.Response!.StatusCode);
            Assert.Equal(100, (await TemplateTestKit.JsonAsync(created.Response)).GetProperty("fields").GetArrayLength());
        }

        using (var page = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/versions", null))
        {
            Assert.Equal(HttpStatusCode.OK, page.Response!.StatusCode);
            Assert.Equal(1, (await TemplateTestKit.JsonAsync(page.Response)).GetProperty("items").GetArrayLength());
        }

        Assert.Empty(kit.WarningsSince(start));
        await kit.QuiescentAsync();
    }

    [Fact]
    public async Task H2_2_stalled_field_and_metadata_bodies_end_within_their_own_deadlines_quietly()
    {
        // Kestrel's server-wide default minimum body rate (240 B/s after 5 s) would also end a stalled stream; it is disabled
        // here, as a deployment may, so only the readers' own absolute deadlines can end it (security review MN-2).
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(H2_2_stalled_field_and_metadata_bodies_end_within_their_own_deadlines_quietly), Scaled,
            http2Only: true, kestrel: static o => o.Limits.MinRequestBodyDataRate = null);
        var (id, templateTag, _) = await TemplateAsync(kit);
        var start = kit.Host.Logs.Events.Count;
        foreach (var (method, path, headers, size) in new (HttpMethod, string, Dictionary<string, string>, int)[]
        {
            (HttpMethod.Post, kit.Path, Key(), 65_536),
            (HttpMethod.Patch, $"{kit.Path}/{id:D}", new() { ["If-Match"] = templateTag }, 32_768),
        })
        {
            // One chunk, then nothing: only the absolute deadline (2 s + size ÷ 1 MiB/s) can end it on HTTP/2.
            var stall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var probe = Guid.NewGuid().ToString("N");
            var clock = Stopwatch.StartNew();
            var send = kit.Owner.SendAsync(method, path, new PacedContent(new byte[size], 1024, declareLength: true, stallAfter: stall.Task), headers.With(probe), abort: cancel.Token);
            var server = await kit.Host.Recorder.WaitAsync(probe).WaitAsync(TimeSpan.FromSeconds(60), Ct);
            var elapsed = clock.Elapsed;
            await cancel.CancelAsync();
            (await send).Dispose();
            Assert.True(elapsed < TimeSpan.FromSeconds(9), $"{method}: the stalled body ended after {elapsed}");
            Assert.NotEqual(500, server.Status);
        }

        Assert.Empty(kit.WarningsSince(start));
        await kit.QuiescentAsync();
    }

    [Fact]
    public async Task H2_3_a_slow_or_vanished_reader_is_aborted_by_the_response_deadline_and_released_once()
    {
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(H2_3_a_slow_or_vanished_reader_is_aborted_by_the_response_deadline_and_released_once), Scaled, http2Only: true);
        var (id, _, draftTag) = await TemplateAsync(kit);
        using (var grown = await kit.Owner.SendAsync(HttpMethod.Put, $"{kit.Path}/{id:D}/draft", Bytes(Maximal()), new Dictionary<string, string> { ["If-Match"] = draftTag }))
        {
            Assert.Equal(200, (await grown.ServerAsync()).Status);
        }

        var start = kit.Host.Logs.Events.Count;
        var clock = Stopwatch.StartNew();
        using (var slow = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null, headersOnly: true))
        {
            await using var body = await slow.Response!.Content.ReadAsStreamAsync(Ct);
            await body.ReadExactlyAsync(new byte[16_384], Ct);
            var server = await slow.ServerAsync();
            Assert.Equal(200, server.Status); // headers sent; the body cut by the deadline
        }

        // HTTP/2 has no minimum response rate: only the deadline, 2 s + emitted bytes (about 2.9 MB) ÷ 1 MiB/s ≈ 4.8 s, ends it
        // (code review Minor 3: three bytes per character made it about 10.2 s).
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"aborted after {clock.Elapsed}");
        TestContext.Current.SendDiagnosticMessage($"H2-3 slow reader aborted after {clock.Elapsed.TotalSeconds:F1} s");
        await kit.QuiescentAsync();

        var probe = Guid.NewGuid().ToString("N");
        var gone = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null, new Dictionary<string, string>().With(probe), headersOnly: true);
        gone.Dispose();
        await kit.Host.Recorder.WaitAsync(probe);
        Assert.Empty(kit.WarningsSince(start));
        await kit.QuiescentAsync();
    }

    private static Dictionary<string, string> Key() => new() { ["Idempotency-Key"] = $"t02-{Guid.NewGuid():N}" };

    private static byte[] Maximal() => RequirementFieldBodies.Maximal("a", RequirementFieldBodies.Encoding.CompactUtf8);

    private static async Task<(Guid Id, string TemplateTag, string DraftTag)> TemplateAsync(TemplateKestrelKit kit)
    {
        using var created = await kit.Owner.SendAsync(HttpMethod.Post, kit.Path,
            Bytes(System.Text.Encoding.UTF8.GetBytes(TemplateTestKit.CreateBody("T", null, TemplateTestKit.Field("a", 0)))), Key());
        Assert.True(created.Response?.StatusCode == HttpStatusCode.Created,
            $"create over HTTP/{created.Response?.Version}: {(created.Response is null ? created.TransportError : created.Response.StatusCode + " " + await created.Response.Content.ReadAsStringAsync(Ct))}");
        var id = (await TemplateTestKit.JsonAsync(created.Response!)).GetProperty("id").GetGuid();
        var templateTag = created.Response!.Headers.ETag!.ToString();
        using var draft = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null);
        return (id, templateTag, draft.Response!.Headers.ETag!.ToString());
    }
}
