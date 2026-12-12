using System.Diagnostics;
using System.Net;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using DocRelay.IntegrationTests.Database;
using DocRelay.Tests.RequirementConsumer.Application;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Templates.RequirementFieldBodies;
using static DocRelay.IntegrationTests.Templates.RequirementProbeKit;

namespace DocRelay.IntegrationTests.Templates;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProbeConcurrencyCharacterizationCollection
{
    public const string Name = "Probe concurrency characterization (serial: process-wide memory figures, forced GCs)";
}

/// <summary>
/// T01-T03 §8.19 opt-in characterization (owner decision 3, 2026-12-12; runs only when T01_TRAJECTORY_PATH is set; never
/// a CI assertion): process-wide memory trajectory of concurrent probe requests through the real pipeline (TestServer,
/// session, CSRF, authorization, the probe's 4-permit gate taken before buffering, body buffer, validator and handler
/// `ParseList` calls, tenant transaction, response). `clients` callers send bursts of requests; idle gaps separate the
/// bursts and a cooldown follows, without forced collections until the end. A timer samples the working set,
/// GC.GetTotalMemory(false) and the last GC's committed bytes; the GC points seen are recorded with their heap, committed,
/// fragmentation and LOH sizes. The figures include the test host, client and database driver and are not codec figures.
/// The load is bounded by a fixed request count and a time limit. Synthetic data only.
/// The probe's test-only <see cref="ProbeObservations"/> singleton keeps a strong reference to every request's body
/// array (TM-69 buffer-identity evidence), which would otherwise accumulate for the life of the host; it is cleared after
/// every request and before each snapshot, so at most the in-flight requests' entries are held (T01-T03 §8.19).
/// It runs serially (no other class shares the process-wide figures). All clients share the owner's session browser;
/// that is safe only because the probe POST never sets a cookie (the session cookie is written at sign-in only).
/// </summary>
[Collection(ProbeConcurrencyCharacterizationCollection.Name)]
public sealed class RequirementFieldProbeConcurrencyCharacterization(PostgresFixture fixture) : IAsyncLifetime
{
    private const int Bursts = 3, RequestsPerBurst = 6, GapMs = 2000, CooldownMs = 10000, SampleMs = 50, LoadLimitMs = 120000;
    private static readonly string? Output = Environment.GetEnvironmentVariable("T01_TRAJECTORY_PATH");
    private RequirementProbeKit _kit = null!;

    public async ValueTask InitializeAsync()
    {
        if (Output is { Length: > 0 })
        {
            _kit = await RequirementProbeKit.CreateAsync(fixture, nameof(RequirementFieldProbeConcurrencyCharacterization));
        }
    }

    public ValueTask DisposeAsync() => _kit is null ? ValueTask.CompletedTask : _kit.DisposeAsync();

    [Fact]
    public async Task Characterize_concurrent_probe_requests()
    {
        Assert.SkipUnless(Output is { Length: > 0 }, "opt-in characterization (set T01_TRAJECTORY_PATH)");
        var bodies = new (string Name, byte[] Body)[]
        {
            ("http fourbyte-compact", Maximal("\U0001F600", RequirementFieldBodies.Encoding.CompactUtf8)),
            ("http bmp-escaped", Maximal("ş", RequirementFieldBodies.Encoding.DefaultEscaped)),
        };
        foreach (var (name, body) in bodies)
        {
            foreach (var clients in new[] { 1, 2, 4, 8 })
            {
                await RunAsync(name, body, clients);
            }
        }
    }

    private async Task RunAsync(string name, byte[] body, int clients)
    {
        var ct = TestContext.Current.CancellationToken;
        var observations = _kit.Default.Services.GetRequiredService<ProbeObservations>();
        for (var i = 0; i < 2; i++)
        {
            using var warm = await PostBytesAsync(_kit.Owner.Browser, _kit.WorkspaceId, body);
            Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        }

        observations.Clear();
        Collect();
        var pre = Snapshot();
        var startGcIndex = GC.GetGCMemoryInfo(GCKind.Any).Index;
        var samples = new List<object>();
        var gcPoints = new SortedDictionary<long, object>();
        var latencies = new List<double>();
        var phase = "load";
        var completed = 0;
        var on = true;
        var clock = Stopwatch.StartNew();
        var gen0 = GC.CollectionCount(0);
        var gen1 = GC.CollectionCount(1);
        var gen2 = GC.CollectionCount(2);
        var pause0 = GC.GetTotalPauseDuration();
        var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
        long maxWorkingSet = 0, maxTotalMemory = 0, maxCommitted = 0, maxHeapAtGc = 0;
        var sampler = new Thread(() =>
        {
            while (Volatile.Read(ref on))
            {
                var info = GC.GetGCMemoryInfo(GCKind.Any);
                var ws = Environment.WorkingSet;
                var total = GC.GetTotalMemory(forceFullCollection: false);
                lock (samples)
                {
                    samples.Add(new
                    {
                        tMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1), phase = Volatile.Read(ref phase), completed = Volatile.Read(ref completed),
                        totalMemoryBytes = total, workingSetBytes = ws, lastGcCommittedBytes = info.TotalCommittedBytes,
                        gen0 = GC.CollectionCount(0) - gen0, gen1 = GC.CollectionCount(1) - gen1, gen2 = GC.CollectionCount(2) - gen2,
                    });
                    maxWorkingSet = Math.Max(maxWorkingSet, ws);
                    maxTotalMemory = Math.Max(maxTotalMemory, total);
                    maxCommitted = Math.Max(maxCommitted, info.TotalCommittedBytes);
                    foreach (var kind in new[] { GCKind.Ephemeral, GCKind.FullBlocking, GCKind.Background })
                    {
                        var g = GC.GetGCMemoryInfo(kind);
                        if (g.Index <= startGcIndex || gcPoints.ContainsKey(g.Index))
                        {
                            continue;
                        }

                        gcPoints[g.Index] = new
                        {
                            index = g.Index, tMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1), phase = Volatile.Read(ref phase), kind = kind.ToString(),
                            generation = g.Generation, compacted = g.Compacted, heapSizeBytes = g.HeapSizeBytes, committedBytes = g.TotalCommittedBytes,
                            fragmentedBytes = g.FragmentedBytes, promotedBytes = g.PromotedBytes, lohSizeAfterBytes = g.GenerationInfo[3].SizeAfterBytes,
                            lohFragmentationAfterBytes = g.GenerationInfo[3].FragmentationAfterBytes,
                        };
                        maxHeapAtGc = Math.Max(maxHeapAtGc, g.HeapSizeBytes);
                    }
                }

                Thread.Sleep(SampleMs);
            }
        }) { IsBackground = true };
        sampler.Start();

        var load = Stopwatch.StartNew();
        var truncated = false;
        long allocated;
        object endOfCooldown;
        try
        {
            for (var b = 0; b < Bursts && !truncated; b++)
            {
                Volatile.Write(ref phase, "load");
                await Task.WhenAll(Enumerable.Range(0, clients).Select(async _ =>
                {
                    for (var r = 0; r < RequestsPerBurst; r++)
                    {
                        if (load.ElapsedMilliseconds > LoadLimitMs)
                        {
                            truncated = true;
                            return;
                        }

                        var started = Stopwatch.GetTimestamp();
                        using var response = await PostBytesAsync(_kit.Owner.Browser, _kit.WorkspaceId, body);
                        await response.Content.LoadIntoBufferAsync(ct);
                        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                        observations.Clear();
                        lock (latencies)
                        {
                            latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                        }

                        Interlocked.Increment(ref completed);
                    }
                }));
                if (b < Bursts - 1)
                {
                    Volatile.Write(ref phase, "gap");
                    await Task.Delay(GapMs, ct);
                }
            }

            load.Stop();
            observations.Clear();
            allocated = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
            Volatile.Write(ref phase, "cooldown");
            await Task.Delay(CooldownMs, ct);
            endOfCooldown = Snapshot();
        }
        finally
        {
            // Stop the sampler even when a request assertion fails, so no thread outlives the run.
            Volatile.Write(ref on, false);
            sampler.Join();
        }

        var gcCounts = new { gen0 = GC.CollectionCount(0) - gen0, gen1 = GC.CollectionCount(1) - gen1, gen2 = GC.CollectionCount(2) - gen2 };
        var pauseMs = (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds;
        Collect();
        var post = Snapshot();
        var sorted = latencies.Order().ToArray();
        File.AppendAllText(Output!, JsonSerializer.Serialize(new
        {
            kind = "http-trajectory", workload = name, clients, probePermits = 4, wireBytes = body.Length, bursts = Bursts, requestsPerBurst = RequestsPerBurst,
            gapMs = GapMs, cooldownMs = CooldownMs, sampleMs = SampleMs, loadLimitMs = LoadLimitMs, probeObservationsClearedPerRequest = true,
            runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription, arch = RuntimeInformation.ProcessArchitecture.ToString(),
            processors = Environment.ProcessorCount, serverGc = GCSettings.IsServerGC, latencyMode = GCSettings.LatencyMode.ToString(),
            requestsCompleted = completed, truncated, loadMs = load.Elapsed.TotalMilliseconds, requestsPerSecond = completed / load.Elapsed.TotalSeconds,
            latencyMs = new { median = Pct(sorted, 0.5), p95 = Pct(sorted, 0.95), max = sorted.Length == 0 ? 0 : sorted[^1] },
            processAllocatedBytes = allocated, gcCounts, gcPauseMsTotal = pauseMs,
            sampledPeaks = new { workingSetBytes = maxWorkingSet, totalMemoryBytes = maxTotalMemory, lastGcCommittedBytes = maxCommitted },
            gcPointPeaks = new { heapSizeBytes = maxHeapAtGc, observedGcPoints = gcPoints.Count },
            pre, endOfCooldown, postForcedGc = post, samples, gcPoints = gcPoints.Values,
        }) + Environment.NewLine);
    }

    private static object Snapshot()
    {
        var g = GC.GetGCMemoryInfo(GCKind.Any);
        return new
        {
            totalMemoryBytes = GC.GetTotalMemory(forceFullCollection: false), workingSetBytes = Environment.WorkingSet,
            lastGcHeapSizeBytes = g.HeapSizeBytes, lastGcCommittedBytes = g.TotalCommittedBytes, lastGcLohSizeAfterBytes = g.GenerationInfo[3].SizeAfterBytes,
        };
    }

    private static double Pct(double[] sorted, double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];

    private static void Collect()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }
}
