using System.Diagnostics;
using System.Net;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using static DocRelay.IntegrationTests.Templates.TemplateKestrelKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T02 transport rows on real Kestrel with the shipped API log levels (design §20.11, §20.13): TRN-1, TRN-2, ADM-1 (bytes read),
/// ADM-2, ADM-2b, ADM-2c and ADM-3 (HTTP/1.1). The criterion is the server side: the status the server produced, the bytes the
/// application read (outermost counting stream), the absence of Warning+ events, and the admission pool returning to empty
/// (released exactly once: a double release would drive a counter negative or throw). What the client saw is recorded too.
/// </summary>
public sealed class TemplateKestrelTests(PostgresFixture fixture)
{
    private const int C9 = 16_777_216;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TRN_1_C9_is_exact_with_a_declared_length_and_chunked()
    {
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(TRN_1_C9_is_exact_with_a_declared_length_and_chunked));
        var start = kit.Host.Logs.Events.Count;
        using (var exact = await kit.Owner.SendAsync(HttpMethod.Post, kit.Path, Bytes(PaddedCreate(C9)), Key()))
        {
            var server = await exact.ServerAsync();
            Assert.Equal((201, (long)C9), (server.Status, server.AppRead));
        }

        using (var declared = await kit.Owner.SendAsync(HttpMethod.Post, kit.Path, Bytes(PaddedCreate(C9 + 1)), Key()))
        {
            var server = await declared.ServerAsync();
            Assert.Equal((413, 0L), (server.Status, server.AppRead)); // the declared length, before any byte or lookup
        }

        using (var chunked = await kit.Owner.SendAsync(HttpMethod.Post, kit.Path, new PacedContent(PaddedCreate(C9 + 1), 4096, declareLength: false), Key()))
        {
            var server = await chunked.ServerAsync();
            Assert.Equal(413, server.Status);
            Assert.InRange(server.AppRead, C9 + 1, C9 + 4096); // stopped at the first byte past C-9 (read granularity)
        }

        using (var chunkedExact = await kit.Owner.SendAsync(HttpMethod.Post, kit.Path, new PacedContent(PaddedCreate(C9), 4096, declareLength: false), Key()))
        {
            var server = await chunkedExact.ServerAsync();
            Assert.Equal((201, (long)C9), (server.Status, server.AppRead));
        }

        Assert.Empty(kit.WarningsSince(start));
        await kit.QuiescentAsync();
    }

    [Fact]
    public async Task TRN_2_the_host_framing_limit_answers_413_caught_in_the_reader_without_a_warning()
    {
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(TRN_2_the_host_framing_limit_answers_413_caught_in_the_reader_without_a_warning));
        var start = kit.Host.Logs.Events.Count;
        using (var fourKiB = await kit.Owner.SendAsync(HttpMethod.Post, kit.Path, new PacedContent(PaddedCreate(C9), 4096, declareLength: false), Key()))
        {
            var server = await fourKiB.ServerAsync();
            Assert.True(server.Status == 201, $"{server} client: {fourKiB.TransportError} {(fourKiB.Response is null ? "" : await fourKiB.Response.Content.ReadAsStringAsync(Ct))}");
        }

        using (var oneByte = await kit.Owner.SendAsync(HttpMethod.Post, kit.Path, new PacedContent(PaddedCreate(C9), 1, declareLength: false, flush: false), Key()))
        {
            var server = await oneByte.ServerAsync();
            Assert.Equal(413, server.Status); // Kestrel's 30 000 000-byte host limit counts the framing (§20.4)
            Assert.True(server.AppRead < C9, $"read {server.AppRead}");
        }

        Assert.Empty(kit.WarningsSince(start));
        await kit.QuiescentAsync();
    }

    [Fact]
    public async Task ADM_1_anonymous_requests_are_refused_with_zero_application_bytes_read()
    {
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(ADM_1_anonymous_requests_are_refused_with_zero_application_bytes_read));
        using var anonymous = new Session(kit.Host);
        await anonymous.RefreshCsrfAsync(); // a valid anonymous token, allowed Origin, HTTPS (ADM-1a)
        var lookups = kit.Probe.Lookups;
        var keyed = new Dictionary<string, string> { ["Idempotency-Key"] = Guid.NewGuid().ToString("N"), ["If-Match"] = "\"x\"" };
        var template = $"{kit.Path}/{Guid.NewGuid():D}";
        foreach (var (method, path) in new[] { (HttpMethod.Post, kit.Path), (HttpMethod.Put, template + "/draft"), (HttpMethod.Patch, template) })
        {
            using var json = await anonymous.SendAsync(method, path, Bytes(PaddedCreate(C9)), keyed);
            Assert.Equal((401, 0L), Server(await json.ServerAsync()));
            using var form = await anonymous.SendAsync(method, path, Bytes(new byte[1_000_000], "application/x-www-form-urlencoded"), keyed);
            Assert.Equal((401, 0L), Server(await form.ServerAsync())); // ADM-1c: 401, not 415
            using var noToken = await anonymous.SendAsync(method, path, Bytes(PaddedCreate(C9)), keyed, withCsrf: false);
            Assert.Equal((403, 0L), Server(await noToken.ServerAsync())); // ADM-1: CSRF_INVALID without a token
        }

        Assert.Equal(lookups, kit.Probe.Lookups);
        var s = kit.Gate.Snapshot("templates");
        Assert.Equal((0L, 0, 0), (s.Bytes, s.Slots, s.MetadataSlots));
    }

    [Fact]
    public async Task ADM_2_and_2b_a_stalled_body_is_400_on_every_body_route_and_a_client_abort_ends_quietly()
    {
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(ADM_2_and_2b_a_stalled_body_is_400_on_every_body_route_and_a_client_abort_ends_quietly));
        var (id, templateTag, draftTag) = await TemplateAsync(kit);
        var start = kit.Host.Logs.Events.Count;
        foreach (var (method, path, headers) in new (HttpMethod, string, Dictionary<string, string>)[]
        {
            (HttpMethod.Post, kit.Path, Key()),
            (HttpMethod.Put, $"{kit.Path}/{id:D}/draft", new() { ["If-Match"] = draftTag }),
            (HttpMethod.Patch, $"{kit.Path}/{id:D}", new() { ["If-Match"] = templateTag }),
        })
        {
            // Below the minimum rate: one chunk, then nothing until the server has answered (Kestrel's rate check, 10 s grace).
            var stall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var abort = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var probe = Guid.NewGuid().ToString("N");
            var send = kit.Owner.SendAsync(method, path, new PacedContent(new byte[20_000], 1024, declareLength: true, stallAfter: stall.Task), headers.With(probe), abort: abort.Token);
            var server = await kit.Host.Recorder.WaitAsync(probe);
            await abort.CancelAsync();
            (await send).Dispose();
            Assert.True(server.Status == 400, $"{method} {path}: {server.Status}");
        }

        // A client abort during the read: no response, nothing logged at Warning+, released.
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var probe = Guid.NewGuid().ToString("N");
            var send = kit.Owner.SendAsync(HttpMethod.Post, kit.Path, new PacedContent(new byte[1_000_000], 4096, declareLength: true, stallAfter: aborted.Task),
                Key().With(probe), abort: cancel.Token);
            await WaitForReservationAsync(kit);
            await cancel.CancelAsync();
            (await send).Dispose();
            await kit.Host.Recorder.WaitAsync(probe);
        }

        Assert.Empty(kit.WarningsSince(start));
        await kit.QuiescentAsync();
    }

    [Fact]
    public async Task ADM_2c_own_deadlines_abort_without_reaching_the_exception_handler()
    {
        // Test-scaled deadlines (feasibility still holds): grace 2 s, 1 MiB/s, so the absolute body deadline of a 64 KiB body
        // is about 2 s, well before Kestrel's own 10 s rate grace.
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(ADM_2c_own_deadlines_abort_without_reaching_the_exception_handler),
            new Dictionary<string, string?> { ["Templates:Admission:DeadlineGrace"] = "00:00:02", ["Templates:Admission:MinimumBytesPerSecond"] = "1048576" });
        var start = kit.Host.Logs.Events.Count;
        var stall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var probe = Guid.NewGuid().ToString("N");
            var clock = Stopwatch.StartNew();
            var send = kit.Owner.SendAsync(HttpMethod.Post, kit.Path, new PacedContent(new byte[65_536], 1024, declareLength: true, stallAfter: stall.Task),
                Key().With(probe), abort: cancel.Token);
            var server = await kit.Host.Recorder.WaitAsync(probe);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(9), $"the body deadline fired after {clock.Elapsed}"); // ours, not Kestrel's
            await cancel.CancelAsync();
            (await send).Dispose();
            Assert.NotEqual(400, server.Status); // aborted, never a minimum-rate 400 or a handler error
            Assert.NotEqual(500, server.Status);
        }

        // Response deadline: a large draft, a client that never reads the body.
        var (id, _, draftTag) = await TemplateAsync(kit);
        using (var grown = await kit.Owner.SendAsync(HttpMethod.Put, $"{kit.Path}/{id:D}/draft",
            Bytes(Maximal()), new Dictionary<string, string> { ["If-Match"] = draftTag }))
        {
            Assert.Equal(200, (await grown.ServerAsync()).Status);
        }

        using (var slow = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null, headersOnly: true))
        {
            var server = await slow.ServerAsync(); // ends when the server aborts the response
            Assert.Equal(200, server.Status); // headers were sent; the body was cut
        }

        Assert.Empty(kit.WarningsSince(start));
        await kit.QuiescentAsync();
    }

    [Fact]
    public async Task ADM_3_a_slow_or_vanished_reader_is_aborted_within_its_bound_and_released_once()
    {
        // Test-scaled deadlines (as ADM-2c): the response deadline of a ~16 MB draft is about 2 s + 16 s instead of about 286 s;
        // Kestrel's own minimum response rate (the same 1 MiB/s) allows a similar time, so either may abort first.
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(ADM_3_a_slow_or_vanished_reader_is_aborted_within_its_bound_and_released_once),
            new Dictionary<string, string?> { ["Templates:Admission:DeadlineGrace"] = "00:00:02", ["Templates:Admission:MinimumBytesPerSecond"] = "1048576" });
        var (id, _, draftTag) = await TemplateAsync(kit);
        using (var grown = await kit.Owner.SendAsync(HttpMethod.Put, $"{kit.Path}/{id:D}/draft", Bytes(Maximal()), new Dictionary<string, string> { ["If-Match"] = draftTag }))
        {
            Assert.Equal(200, (await grown.ServerAsync()).Status);
        }

        var start = kit.Host.Logs.Events.Count;

        // A reader that reads a little, then stops: Kestrel's minimum response rate (64 KiB/s after 10 s) or the response
        // deadline aborts; the reservation is released once.
        var clock = Stopwatch.StartNew();
        using (var slow = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null, headersOnly: true))
        {
            await using var body = await slow.Response!.Content.ReadAsStreamAsync(Ct);
            await body.ReadExactlyAsync(new byte[16_384], Ct);
            await slow.ServerAsync();
        }

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(40), $"aborted after {clock.Elapsed}"); // bound: 2 s + emitted bytes / 1 MiB/s (+ Kestrel's 10 s grace)
        TestContext.Current.SendDiagnosticMessage($"ADM-3 slow reader aborted after {clock.Elapsed.TotalSeconds:F1} s");
        await kit.QuiescentAsync();

        // A reader that disconnects mid-response.
        var probe = Guid.NewGuid().ToString("N");
        var gone = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null, new Dictionary<string, string>().With(probe), headersOnly: true);
        gone.Dispose();
        await kit.Host.Recorder.WaitAsync(probe);
        Assert.Empty(kit.WarningsSince(start));
        await kit.QuiescentAsync();
    }

    [Fact]
    public async Task PRE_TO_abort_a_client_abort_during_a_blocked_size_statement_ends_quietly_not_as_a_timeout_503()
    {
        // Security review N-1: Npgsql reports a cancellation as 57014 inside an OperationCanceledException; only a real
        // statement timeout is a 503 (§10.10). A gone client gets no response and no Warning+ event.
        await using var kit = await TemplateKestrelKit.CreateAsync(fixture, nameof(PRE_TO_abort_a_client_abort_during_a_blocked_size_statement_ends_quietly_not_as_a_timeout_503));
        var (id, _, _) = await TemplateAsync(kit);
        var start = kit.Host.Logs.Events.Count;
        await using var admin = new Npgsql.NpgsqlConnection(kit.Host.Db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using var tx = await admin.BeginTransactionAsync(Ct);
        await using (var lockTable = new Npgsql.NpgsqlCommand("LOCK TABLE templates.template_versions IN ACCESS EXCLUSIVE MODE", admin, tx))
        {
            await lockTable.ExecuteNonQueryAsync(Ct);
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var probe = Guid.NewGuid().ToString("N");
        var send = kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null, new Dictionary<string, string>().With(probe), abort: cancel.Token);
        await TemplateLocks.BlockedAppPidAsync(kit.Host.Db);
        await cancel.CancelAsync();
        (await send).Dispose();
        var server = await kit.Host.Recorder.WaitAsync(probe);
        await tx.RollbackAsync(Ct);
        Assert.Equal(["OperationCanceledException"], kit.Probe.MeasureErrors.Select(static e => e.Replace("TaskCanceledException", "OperationCanceledException", StringComparison.Ordinal)).ToList());
        Assert.NotEqual(503, server.Status);
        Assert.Empty(kit.WarningsSince(start));
        await kit.QuiescentAsync();
    }

    // ---------- helpers ----------

    private static (int, long) Server(Api.BodyLimit.BodyServerSide s) => (s.Status, s.AppRead);

    private static Dictionary<string, string> Key() => new() { ["Idempotency-Key"] = $"t02-{Guid.NewGuid():N}" };

    private static byte[] Maximal() => RequirementFieldBodies.Maximal("a", RequirementFieldBodies.Encoding.CompactUtf8);

    private static async Task<(Guid Id, string TemplateTag, string DraftTag)> TemplateAsync(TemplateKestrelKit kit)
    {
        using var created = await kit.Owner.SendAsync(HttpMethod.Post, kit.Path,
            Bytes(System.Text.Encoding.UTF8.GetBytes(TemplateTestKit.CreateBody("T", null, TemplateTestKit.Field("a", 0)))), Key());
        Assert.Equal(HttpStatusCode.Created, created.Response!.StatusCode);
        var id = (await TemplateTestKit.JsonAsync(created.Response)).GetProperty("id").GetGuid();
        var templateTag = created.Response.Headers.ETag!.ToString();
        using var draft = await kit.Owner.SendAsync(HttpMethod.Get, $"{kit.Path}/{id:D}/draft", null);
        return (id, templateTag, draft.Response!.Headers.ETag!.ToString());
    }

    private static async Task WaitForReservationAsync(TemplateKestrelKit kit)
    {
        for (var i = 0; i < 500 && kit.Gate.Snapshot("templates").Bytes == 0; i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.True(kit.Gate.Snapshot("templates").Bytes > 0, "the request never reserved");
    }
}

/// <summary>A request body sent in chunks of <c>chunk</c> bytes, optionally without a declared length, optionally stalling.</summary>
internal sealed class PacedContent : HttpContent
{
    private readonly byte[] body;
    private readonly int chunk;
    private readonly bool declareLength;
    private readonly Task? stallAfter;
    private readonly bool flush;

    public PacedContent(byte[] body, int chunk, bool declareLength, Task? stallAfter = null, bool flush = true)
    {
        this.body = body;
        this.chunk = chunk;
        this.declareLength = declareLength;
        this.stallAfter = stallAfter;
        this.flush = flush;
        Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < body.Length; offset += chunk)
        {
            await stream.WriteAsync(body.AsMemory(offset, Math.Min(chunk, body.Length - offset)), cancellationToken);
            if (flush)
            {
                await stream.FlushAsync(cancellationToken);
            }

            if (stallAfter is not null)
            {
                await stallAfter.WaitAsync(cancellationToken);
            }
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = body.Length;
        return declareLength;
    }
}

internal static class ProbeHeaders
{
    /// <summary>The headers plus a fixed probe id (so the test can await the server record before the client call returns).</summary>
    public static Dictionary<string, string> With(this Dictionary<string, string> headers, string probe) =>
        new(headers) { [Api.BodyLimit.BodyLimitKit.ProbeHeader] = probe };
}
