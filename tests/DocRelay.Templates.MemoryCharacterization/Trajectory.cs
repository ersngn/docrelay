using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Infrastructure.RequirementFields;

namespace DocRelay.Templates.MemoryCharacterization;

/// <summary>
/// T01-T03 §8.19 bounded concurrency investigation (owner decision 3, 2026-12-12), test-only and diagnostic: memory
/// trajectory of `permits` worker threads running bursts of probe-shaped requests, idle gaps between bursts and a
/// cooldown, without forced collections until the very end.
/// <para>
/// Measurement boundaries (each reported separately, never mixed):
/// - **sampled**: a timer thread every `sampleMs` reads the process working set, GC.GetTotalMemory(false) (managed
///   bytes in use including unreachable objects not yet collected), the last GC's committed bytes and, under Linux
///   cgroup v2, `memory.current`. Values between samples are not seen.
/// - **GC points**: every GC whose index the sampler observes through GC.GetGCMemoryInfo(kind) for each kind (the last
///   ephemeral, full blocking and background GC); heap size, committed, fragmentation, promoted bytes and LOH/POH sizes
///   after that GC. Ephemeral GCs between two samples are missed; gen2 GCs are reported by GC index and gaps show any
///   missed GC.
/// - **continuous peak**: only `memory.peak` of the container's cgroup v2 (when present) is a true continuous peak; it
///   covers the whole container lifetime, warm-up included.
/// </para>
/// Each request performs `calls` ParseList calls with the probe's lifetimes: earlier outcomes are dropped and the last
/// one (the handler's) is kept until the request ends. A third call stands for the O-T02-5 fingerprint path. Every
/// outcome is weakly referenced: the count still alive after cooldown (no forced GC) shows delayed reclamation; the
/// count alive after the final forced collection must be zero (no retention).
/// The load stops at `loadLimitMs` even if requests remain (reported as `truncated`). Synthetic data only.
/// </summary>
internal static class Trajectory
{
    private static readonly RequirementFieldCodec Codec = new();

    public static object Run(string workload, int permits, int calls, int bursts, int requestsPerBurst, int gapMs, int cooldownMs, int sampleMs, int loadLimitMs)
    {
        // Self-bounded without an external driver (T01-T03 §8.19 review m-7): fixed caps on every dimension.
        ArgumentOutOfRangeException.ThrowIfLessThan(permits, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(permits, 64);
        ArgumentOutOfRangeException.ThrowIfLessThan(calls, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(calls, 3);
        ArgumentOutOfRangeException.ThrowIfLessThan(bursts, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bursts, 100);
        ArgumentOutOfRangeException.ThrowIfLessThan(requestsPerBurst, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requestsPerBurst, 100);
        ArgumentOutOfRangeException.ThrowIfNegative(gapMs);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(gapMs, 60_000);
        ArgumentOutOfRangeException.ThrowIfNegative(cooldownMs);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cooldownMs, 300_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleMs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sampleMs, 10_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(loadLimitMs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(loadLimitMs, 600_000);
        var body = Workloads.Build(workload);
        var fields = Workloads.FieldsOf(body);
        for (var i = 0; i < 10; i++)
        {
            _ = Codec.ParseList(fields, "fields", 10);
        }

        Collect();
        var pre = Snapshot();
        var startGcIndex = GC.GetGCMemoryInfo(GCKind.Any).Index;
        var weak = new WeakReference?[bursts * permits * requestsPerBurst * calls];
        var latencies = new double[bursts * permits * requestsPerBurst];
        Array.Fill(latencies, double.NaN); // unfilled slots (a truncated run) are excluded, not counted as 0 ms
        var samples = new List<object>();
        var gcPoints = new SortedDictionary<long, object>();
        var phase = "load";
        var burst = 0;
        var completed = 0;
        var on = true;
        var clock = Stopwatch.StartNew();
        long maxWorkingSet = 0, maxTotalMemory = 0, maxCommittedAtLastGc = 0, maxHeapAtGc = 0, maxCommittedAtGc = 0;
        long? maxCgroupCurrent = null;
        var gen0 = GC.CollectionCount(0);
        var gen1 = GC.CollectionCount(1);
        var gen2 = GC.CollectionCount(2);
        var pause0 = GC.GetTotalPauseDuration();
        var alloc0 = GC.GetTotalAllocatedBytes(precise: true);

        var sampler = new Thread(() =>
        {
            while (Volatile.Read(ref on))
            {
                var info = GC.GetGCMemoryInfo(GCKind.Any);
                var ws = System.Environment.WorkingSet;
                var total = GC.GetTotalMemory(forceFullCollection: false);
                var cg = CgroupLong("memory.current");
                lock (samples)
                {
                    samples.Add(new
                    {
                        tMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1), phase = Volatile.Read(ref phase), burst = Volatile.Read(ref burst),
                        completed = Volatile.Read(ref completed), allocatedBytes = GC.GetTotalAllocatedBytes(precise: false) - alloc0,
                        totalMemoryBytes = total, workingSetBytes = ws, lastGcIndex = info.Index, lastGcCommittedBytes = info.TotalCommittedBytes,
                        cgroupCurrentBytes = cg, gen0 = GC.CollectionCount(0) - gen0, gen1 = GC.CollectionCount(1) - gen1, gen2 = GC.CollectionCount(2) - gen2,
                    });
                    maxWorkingSet = Math.Max(maxWorkingSet, ws);
                    maxTotalMemory = Math.Max(maxTotalMemory, total);
                    maxCommittedAtLastGc = Math.Max(maxCommittedAtLastGc, info.TotalCommittedBytes);
                    maxCgroupCurrent = cg is null ? maxCgroupCurrent : Math.Max(maxCgroupCurrent ?? 0, cg.Value);
                    foreach (var kind in new[] { GCKind.Ephemeral, GCKind.FullBlocking, GCKind.Background })
                    {
                        var g = GC.GetGCMemoryInfo(kind);
                        if (g.Index <= startGcIndex || gcPoints.ContainsKey(g.Index))
                        {
                            continue;
                        }

                        var gens = g.GenerationInfo;
                        gcPoints[g.Index] = new
                        {
                            index = g.Index, tMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1), phase = Volatile.Read(ref phase), kind = kind.ToString(),
                            generation = g.Generation, compacted = g.Compacted, concurrent = g.Concurrent,
                            heapSizeBytes = g.HeapSizeBytes, committedBytes = g.TotalCommittedBytes, fragmentedBytes = g.FragmentedBytes,
                            promotedBytes = g.PromotedBytes, gen2SizeAfterBytes = gens[2].SizeAfterBytes,
                            lohSizeAfterBytes = gens[3].SizeAfterBytes, lohFragmentationAfterBytes = gens[3].FragmentationAfterBytes,
                            pohSizeAfterBytes = gens[4].SizeAfterBytes, memoryLoadBytes = g.MemoryLoadBytes,
                        };
                        maxHeapAtGc = Math.Max(maxHeapAtGc, g.HeapSizeBytes);
                        maxCommittedAtGc = Math.Max(maxCommittedAtGc, g.TotalCommittedBytes);
                    }
                }

                Thread.Sleep(sampleMs);
            }
        }) { IsBackground = true };
        sampler.Start();

        var truncated = false;
        var loadWatch = Stopwatch.StartNew();
        for (var b = 0; b < bursts && !truncated; b++)
        {
            Volatile.Write(ref burst, b);
            Volatile.Write(ref phase, "load");
            var workers = Enumerable.Range(0, permits).Select(w => new Thread(() =>
            {
                try
                {
                    Work(w);
                }
                catch (Exception e)
                {
                    // Fail fast with a non-zero exit (for example OutOfMemoryException under a container limit) instead
                    // of leaving a process behind; the run then reports no result (review m-7).
                    Console.Error.WriteLine($"trajectory worker failed: {e.GetType().Name}");
                    System.Environment.Exit(70);
                }
            })).ToList();

            void Work(int w)
            {
                for (var r = 0; r < requestsPerBurst; r++)
                {
                    if (loadWatch.ElapsedMilliseconds > loadLimitMs)
                    {
                        truncated = true;
                        return;
                    }

                    var request = ((b * permits) + w) * requestsPerBurst + r;
                    var started = Stopwatch.GetTimestamp();
                    RequirementFieldListOutcome? kept = null;
                    for (var c = 0; c < calls; c++)
                    {
                        kept = Codec.ParseList(fields, "fields", 10);
                        weak[(request * calls) + c] = new WeakReference(kept);
                    }

                    latencies[request] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    GC.KeepAlive(kept);
                    Interlocked.Increment(ref completed);
                }
            }

            workers.ForEach(static t => t.Start());
            workers.ForEach(static t => t.Join());
            if (b < bursts - 1 && gapMs > 0)
            {
                Volatile.Write(ref phase, "gap");
                Thread.Sleep(gapMs);
            }
        }

        loadWatch.Stop();
        var loadMs = loadWatch.Elapsed.TotalMilliseconds;
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
        Volatile.Write(ref phase, "cooldown");
        Thread.Sleep(cooldownMs);
        var aliveAfterCooldown = weak.Count(static w => w is { IsAlive: true });
        var endOfCooldown = Snapshot();
        Volatile.Write(ref on, false);
        sampler.Join();
        var gcCounts = new { gen0 = GC.CollectionCount(0) - gen0, gen1 = GC.CollectionCount(1) - gen1, gen2 = GC.CollectionCount(2) - gen2 };
        var pauseMs = (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds;
        Collect();
        var aliveAfterForcedGc = weak.Count(static w => w is { IsAlive: true });
        var post = Snapshot();
        var done = latencies.Where(static l => !double.IsNaN(l)).Order().ToArray();
        return new
        {
            kind = "trajectory", workload, permits, calls, bursts, requestsPerBurst, gapMs, cooldownMs, sampleMs, loadLimitMs,
            wireBytes = body.Length, codecInputBytes = fields.Length,
            runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription, arch = RuntimeInformation.ProcessArchitecture.ToString(),
            processors = System.Environment.ProcessorCount, serverGc = GCSettings.IsServerGC, latencyMode = GCSettings.LatencyMode.ToString(),
            gcConcurrentSwitch = AppContext.TryGetSwitch("System.GC.Concurrent", out var cc) ? cc : (bool?)null,
            totalAvailableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, cgroupMemoryMax = CgroupText("memory.max"),
            requestsCompleted = completed, outcomesCreated = weak.Count(static w => w is not null), truncated, loadMs,
            requestsPerSecond = completed / (loadMs / 1000), latencyMs = new { median = Pct(done, 0.5), p95 = Pct(done, 0.95), max = done.Length == 0 ? 0 : done[^1] },
            allocatedBytes = allocated, gcCounts, gcPauseMsTotal = pauseMs,
            sampledPeaks = new { workingSetBytes = maxWorkingSet, totalMemoryBytes = maxTotalMemory, lastGcCommittedBytes = maxCommittedAtLastGc, cgroupCurrentBytes = maxCgroupCurrent },
            gcPointPeaks = new { heapSizeBytes = maxHeapAtGc, committedBytes = maxCommittedAtGc, observedGcPoints = gcPoints.Count, firstGcIndexAfterStart = startGcIndex + 1 },
            cgroupMemoryPeakBytes = CgroupLong("memory.peak"),
            aliveAfterCooldownNoForcedGc = aliveAfterCooldown, aliveAfterForcedGc,
            pre, endOfCooldown, postForcedGc = post,
            samples, gcPoints = gcPoints.Values,
        };
    }

    private static object Snapshot()
    {
        var g = GC.GetGCMemoryInfo(GCKind.Any);
        return new
        {
            totalMemoryBytes = GC.GetTotalMemory(forceFullCollection: false), workingSetBytes = System.Environment.WorkingSet,
            lastGcHeapSizeBytes = g.HeapSizeBytes, lastGcCommittedBytes = g.TotalCommittedBytes, lastGcFragmentedBytes = g.FragmentedBytes,
            lastGcLohSizeAfterBytes = g.GenerationInfo[3].SizeAfterBytes, cgroupCurrentBytes = CgroupLong("memory.current"),
        };
    }

    private static double Pct(double[] sorted, double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];

    private static string? CgroupText(string name)
    {
        var path = Path.Combine("/sys/fs/cgroup", name);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }

    private static long? CgroupLong(string name) => long.TryParse(CgroupText(name), out var v) ? v : null;

    private static void Collect()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }
}
