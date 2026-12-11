using System.Diagnostics;
using System.Net;
using System.Text.Json;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using static DocRelay.IntegrationTests.Templates.RequirementFieldBodies;
using static DocRelay.IntegrationTests.Templates.RequirementProbeKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T01-T03 opt-in characterization (runs only when T01_MEASUREMENTS_PATH is set; never a CI assertion): process-wide
/// allocation and latency of one probe request through the real pipeline (TestServer, session, CSRF, authorization,
/// validator, tenant transaction, handler, response). Process-wide counters include the test host and client work for
/// the request (the body is built before the measured section), so they are an upper bound for the request.
/// </summary>
public sealed class RequirementFieldProbeMemoryCharacterization(PostgresFixture fixture) : IAsyncLifetime
{
    private RequirementProbeKit _kit = null!;
    private static readonly string? Output = Environment.GetEnvironmentVariable("T01_MEASUREMENTS_PATH");

    public async ValueTask InitializeAsync()
    {
        if (Output is { Length: > 0 })
        {
            _kit = await RequirementProbeKit.CreateAsync(fixture, nameof(RequirementFieldProbeMemoryCharacterization));
        }
    }

    public ValueTask DisposeAsync() => _kit is null ? ValueTask.CompletedTask : _kit.DisposeAsync();

    [Fact]
    public async Task Characterize_probe_requests()
    {
        Assert.SkipUnless(Output is { Length: > 0 }, "opt-in characterization (set T01_MEASUREMENTS_PATH)");
        var bodies = new (string Name, byte[] Body)[]
        {
            ("http ascii-compact", Maximal("a", RequirementFieldBodies.Encoding.CompactUtf8)),
            ("http fourbyte-compact", Maximal("\U0001F600", RequirementFieldBodies.Encoding.CompactUtf8)),
            ("http bmp-escaped", Maximal("ş", RequirementFieldBodies.Encoding.DefaultEscaped)),
            ("http normal", System.Text.Encoding.UTF8.GetBytes("""{"fields":[{"fieldKey":"a","label":"A","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}]}""")),
        };
        foreach (var (name, body) in bodies)
        {
            for (var i = 0; i < 4; i++)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                var alloc = GC.GetTotalAllocatedBytes(precise: true);
                var pause = GC.GetTotalPauseDuration();
                var watch = Stopwatch.StartNew();
                using var response = await PostBytesAsync(_kit.Owner.Browser, _kit.WorkspaceId, body);
                await response.Content.LoadIntoBufferAsync(TestContext.Current.CancellationToken);
                watch.Stop();
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                if (i == 0)
                {
                    continue; // warm-up
                }

                File.AppendAllText(Output!, JsonSerializer.Serialize(new
                {
                    kind = "http", workload = name, wireBytes = body.Length, iteration = i,
                    processAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - alloc,
                    gcPauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds, wallMs = watch.Elapsed.TotalMilliseconds,
                    gcCommittedBytes = GC.GetGCMemoryInfo().TotalCommittedBytes,
                }) + Environment.NewLine);
            }
        }
    }
}
