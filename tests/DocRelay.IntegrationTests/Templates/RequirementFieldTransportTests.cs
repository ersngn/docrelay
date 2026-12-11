using System.Net;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Tests.RequirementConsumer.Endpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DocRelay.IntegrationTests.Templates.RequirementFieldBodies;
using static DocRelay.IntegrationTests.Templates.RequirementProbeKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T01-T03, ADR-020 C-9 through the test-only probe: the 16 777 216-byte budget on bytes actually read (with and without
/// Content-Length), the deterministic 413 PAYLOAD_TOO_LARGE, the maximal valid bodies in each encoding (TM-70, TM-71), and
/// the concurrency permit taken before buffering and released on every path (TM-92).
/// </summary>
public sealed class RequirementFieldTransportTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int Budget = RequirementFieldsProbeEndpoints.BodyBudget;
    private RequirementProbeKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await RequirementProbeKit.CreateAsync(fixture, nameof(RequirementFieldTransportTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private ProbeBodyGate Gate(Api.TestApiHost host) => host.Services.GetRequiredService<ProbeBodyGate>();

    [Fact]
    public void The_budget_is_exactly_16_MiB() => Assert.Equal(16_777_216, Budget);

    [Fact] // TM-70: Content-Length over the budget is refused before any buffering (no permit taken)
    public async Task TM_70_a_declared_length_over_the_budget_is_413_before_reading()
    {
        var gate = Gate(_kit.Default);
        var acquired = gate.Acquired;
        using var response = await PostBytesAsync(_kit.Owner.Browser, _kit.WorkspaceId, Padded(Budget + 1));
        var problem = await ProblemAsync(response);
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, (string?)"PAYLOAD_TOO_LARGE"), (problem.Status, problem.Code));
        Assert.Empty(problem.Errors);
        Assert.Equal(acquired, gate.Acquired);
    }

    [Fact] // TM-70: the exact boundary with Content-Length is accepted
    public async Task TM_70_exactly_the_budget_is_accepted()
    {
        using var response = await PostBytesAsync(_kit.Owner.Browser, _kit.WorkspaceId, Padded(Budget));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact] // TM-70: without Content-Length: exact boundary accepted, one byte more is 413 and reading stops
    public async Task TM_70_chunked_bodies_are_counted_while_reading()
    {
        var exact = Padded(Budget);
        using (var ok = await _kit.Owner.Browser.SendAsync(HttpMethod.Post, Path(_kit.WorkspaceId), new RawContent(Chunked(exact))))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using (var over = await _kit.Owner.Browser.SendAsync(HttpMethod.Post, Path(_kit.WorkspaceId), new RawContent(Chunked(Padded(Budget + 1)))))
        {
            Assert.Equal("PAYLOAD_TOO_LARGE", (await ProblemAsync(over)).Code);
        }

        var huge = new CountingStreamContent(48L * 1024 * 1024, (byte)'a');
        using (var stopped = await _kit.Owner.Browser.SendAsync(HttpMethod.Post, Path(_kit.WorkspaceId), new RawContent(huge)))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, stopped.StatusCode);
        }

        Assert.True(huge.Sent < 24L * 1024 * 1024, $"reading stopped near the budget; the client wrote {huge.Sent} bytes of 48 MiB");
        Assert.Equal(0, Gate(_kit.Default).BufferedInFlight);
    }

    public static TheoryData<string, string, int, int> MaximalBodies() => new()
    {
        // name, text unit, encoding, expected status
        { "compact UTF-8, 4-byte scalars", "\U0001F600", (int)RequirementFieldBodies.Encoding.CompactUtf8, 200 },
        { "compact UTF-8, ASCII", "a", (int)RequirementFieldBodies.Encoding.CompactUtf8, 200 },
        { "System.Text.Json default escaping, BMP (Turkish)", "ş", (int)RequirementFieldBodies.Encoding.DefaultEscaped, 200 },
        { "escaped supplementary scalars (two surrogate escapes each)", "\U0001F600", (int)RequirementFieldBodies.Encoding.DefaultEscaped, 413 },
    };

    [Theory] // TM-71
    [MemberData(nameof(MaximalBodies))]
    public async Task TM_71_maximal_valid_bodies_in_each_encoding(string name, string unit, int encoding, int status)
    {
        var body = Maximal(unit, (RequirementFieldBodies.Encoding)encoding);
        TestContext.Current.SendDiagnosticMessage($"{name}: {body.Length} bytes ({body.Length / 1048576.0:F2} MiB)");
        using var chunked = await _kit.Owner.Browser.SendAsync(HttpMethod.Post, Path(_kit.WorkspaceId), new RawContent(Chunked(body)));
        Assert.Equal(status, (int)chunked.StatusCode);
        if (status == 200)
        {
            Assert.Equal(100, (await JsonAsync(chunked)).GetProperty("fields").GetArrayLength());
        }
        else
        {
            Assert.Equal("PAYLOAD_TOO_LARGE", (await ProblemAsync(chunked)).Code);
        }
    }

    [Fact] // TM-92: the permit is taken before buffering; a non-member's oversized body waits without buffering
    public async Task TM_92_buffering_never_starts_before_the_permit_and_every_path_releases_it()
    {
        var (host, _, owner, workspace) = await _kit.CountingAsync(static s => s.Replace(ServiceDescriptor.Singleton(new ProbeBodyGate(1))));
        var gate = Gate(host);
        var outsider = await _kit.Workspaces.SignedInUserAsync(host);

        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new CountingStreamContent(1024 * 1024, (byte)'a', hold);
        var first = owner.Browser.SendAsync(HttpMethod.Post, Path(workspace), new RawContent(slow));
        await slow.FirstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => gate.Active == 1 && gate.BufferedInFlight > 0);

        var oversized = new CountingStreamContent(32L * 1024 * 1024, (byte)'b');
        var second = outsider.Browser.SendAsync(HttpMethod.Post, Path(workspace), new RawContent(oversized));
        await WaitUntilAsync(() => gate.Waiting == 1);
        var bufferedWhileWaiting = gate.BufferedInFlight;
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(1, gate.Active);
        Assert.Equal(bufferedWhileWaiting, gate.BufferedInFlight); // the waiting request buffers nothing
        Assert.True(gate.BufferedInFlight <= 1024 * 1024);

        hold.SetResult();
        using (var a = await first)
        {
            Assert.Equal(HttpStatusCode.BadRequest, a.StatusCode); // an unterminated JSON prefix: unreadable envelope
        }

        using (var b = await second)
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, b.StatusCode); // transport refusal before authorization
        }

        // cancellation while waiting, and a body stream that fails while buffering, release (or never take) the permit
        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = owner.Browser.SendAsync(HttpMethod.Post, Path(workspace), new RawContent(new CountingStreamContent(1024 * 1024, (byte)'a', block)));
        await WaitUntilAsync(() => gate.Active == 1);
        using (var cts = new CancellationTokenSource())
        {
            var cancelled = owner.Browser.SendAsync(HttpMethod.Post, Path(workspace), new RawContent(new CountingStreamContent(1024, (byte)'a')), cancellation: cts.Token);
            await WaitUntilAsync(() => gate.Waiting == 1);
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        }

        await WaitUntilAsync(() => gate.Waiting == 0);
        block.SetResult();
        (await holder).Dispose();
        using (var failing = await owner.Browser.SendAsync(HttpMethod.Post, Path(workspace), new RawContent(new FailingContent())).ContinueWith(static t => t.IsFaulted ? null : t.Result))
        {
        }

        using (var valid = await PostAsync(owner.Browser, workspace, """{"fields":[{"fieldKey":"a","label":"","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}]}"""))
        {
            Assert.Equal(HttpStatusCode.BadRequest, valid.StatusCode); // validation failure path
        }

        await WaitUntilAsync(() => gate.Active == 0);
        Assert.Equal(gate.Acquired, gate.Released);
        Assert.Equal(1, gate.MaxActive);
        Assert.Equal(0, gate.BufferedInFlight);
    }

    private static HttpContent Chunked(byte[] body)
    {
        var content = new StreamContent(new NonSeekable(body));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return content;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached in time");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A read-only, non-seekable stream: StreamContent then has no length and the request is sent chunked.</summary>
    private sealed class NonSeekable(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }

    private sealed class FailingContent : HttpContent
    {
        public FailingContent() => Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync("{\"fields\":["u8.ToArray());
            throw new IOException("synthetic client failure while sending");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
