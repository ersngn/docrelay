using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Domain.RequirementFields;
using DocRelay.Templates.Infrastructure.RequirementFields;
using DocRelay.Templates.MemoryCharacterization;

// Modes: all | single <workload> <calls> | attribution <workload> | concurrency <workload> <permits> | trajectory (see Trajectory.cs)
var mode = args.Length > 0 ? args[0] : "all";
switch (mode)
{
    case "single":
        Console.WriteLine(JsonSerializer.Serialize(Measure.Single(args[1], int.Parse(args[2]), args.Length > 3 ? int.Parse(args[3]) : 10)));
        break;
    case "pooled":
        Console.WriteLine(JsonSerializer.Serialize(Measure.Pooled(args[1])));
        break;
    case "surrogate":
        Console.WriteLine(JsonSerializer.Serialize(Measure.Surrogate()));
        break;
    case "samples":
        // TM-81 acceptance and calibration (T01-T03 §8.15/§8.16 m-6): no event listener; every warmed sample printed.
        Console.WriteLine(JsonSerializer.Serialize(Measure.Samples(args[1], int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), args.Length > 5 ? int.Parse(args[5]) : 10)));
        break;
    case "calibrate":
        Calibrate(args[1]);
        break;
    case "attribution":
        Console.WriteLine(JsonSerializer.Serialize(Measure.Attribution(args[1])));
        break;
    case "concurrency":
        Console.WriteLine(JsonSerializer.Serialize(Measure.Concurrency(args[1], int.Parse(args[2]))));
        break;
    case "trajectory":
        // T01-T03 §8.19 (owner decision 3): trajectory <workload> <permits> <calls> <bursts> <requestsPerBurst> <gapMs> <cooldownMs> <sampleMs> <loadLimitMs>
        Console.WriteLine(JsonSerializer.Serialize(Trajectory.Run(args[1], int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), int.Parse(args[5]), int.Parse(args[6]), int.Parse(args[7]), int.Parse(args[8]), int.Parse(args[9]))));
        break;
    default:
        Orchestrate(args.Length > 1 ? args[1] : "measurements.jsonl");
        break;
}

/// <summary>TM-81 calibration: 3 fresh processes x 10 warmed iterations per asserted workload and call count.</summary>
static void Calibrate(string output)
{
    var self = Environment.ProcessPath!;
    var dll = typeof(Measure).Assembly.Location;
    using var file = new StreamWriter(output);
    foreach (var (workload, cap) in Measure.AssertedWorkloads)
    {
        foreach (var calls in new[] { 1, 2, 3 })
        {
            for (var process = 0; process < 3; process++)
            {
                var start = new ProcessStartInfo(self) { RedirectStandardOutput = true, UseShellExecute = false };
                if (Path.GetFileNameWithoutExtension(self) == "dotnet")
                {
                    start.ArgumentList.Add(dll);
                }

                foreach (var a in new[] { "samples", workload, calls.ToString(), "10", "10", cap.ToString() })
                {
                    start.ArgumentList.Add(a);
                }

                using var child = Process.Start(start)!;
                var line = child.StandardOutput.ReadToEnd().Trim();
                child.WaitForExit();
                if (child.ExitCode != 0 || line.Length == 0)
                {
                    throw new InvalidOperationException($"calibration child failed: {workload} x{calls} exit {child.ExitCode}");
                }

                file.WriteLine(line);
            }
        }
    }
}

static void Orchestrate(string output)
{
    var self = Environment.ProcessPath!;
    var dll = typeof(Measure).Assembly.Location;
    var runs = new List<string[]> { new[] { "environment" } };
    foreach (var w in Workloads.Names)
    {
        foreach (var calls in new[] { 1, 2, 3 })
        {
            runs.Add(["single", w, calls.ToString()]);
        }
    }

    foreach (var w in new[] { "many-problems", "ascii-compact", "late-problems-100-fields" })
    {
        foreach (var maxProblems in new[] { "1", "100" })
        {
            runs.Add(["single", w, "1", maxProblems]);
        }
    }

    runs.Add(["pooled", "near-budget-padded"]);
    runs.Add(["surrogate"]);

    foreach (var w in new[] { "ascii-compact", "fourbyte-compact", "bmp-escaped", "normal-5-fields", "many-problems" })
    {
        runs.Add(["attribution", w]);
    }

    foreach (var w in new[] { "fourbyte-compact", "bmp-escaped" })
    {
        foreach (var permits in new[] { 1, 2, 4, 8 })
        {
            runs.Add(["concurrency", w, permits.ToString()]);
        }
    }

    using var file = new StreamWriter(output);
    foreach (var run in runs)
    {
        if (run[0] == "environment")
        {
            file.WriteLine(JsonSerializer.Serialize(Measure.Environment()));
            continue;
        }

        var start = new ProcessStartInfo(self) { RedirectStandardOutput = true, UseShellExecute = false };
        if (self.EndsWith("dotnet", StringComparison.Ordinal))
        {
            start.ArgumentList.Add(dll);
        }

        foreach (var a in run)
        {
            start.ArgumentList.Add(a);
        }

        using var child = Process.Start(start)!;
        var line = child.StandardOutput.ReadToEnd().Trim();
        child.WaitForExit();
        file.WriteLine(line);
        Console.Error.WriteLine($"{string.Join(' ', run)} -> exit {child.ExitCode}");
    }
}

internal static class Measure
{
    private const int Warmup = 3;
    private const int Iterations = 5;
    private static readonly RequirementFieldCodec Codec = new();

    public static object Environment() => new
    {
        kind = "environment",
        runtime = RuntimeInformation.FrameworkDescription,
        os = RuntimeInformation.OSDescription,
        arch = RuntimeInformation.ProcessArchitecture.ToString(),
        processors = System.Environment.ProcessorCount,
        serverGc = GCSettings.IsServerGC,
        concurrentGc = AppContext.TryGetSwitch("System.GC.Concurrent", out var c) ? c : (bool?)null,
        latencyMode = GCSettings.LatencyMode.ToString(),
        totalAvailableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
        commit = ThisAssembly(),
        utc = DateTime.UtcNow,
    };

    private static string ThisAssembly() => typeof(RequirementFieldCodec).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    /// <summary>The TM-81 asserted workloads and their caps (T01-T03 §8.15).</summary>
    public static readonly (string Workload, int Cap)[] AssertedWorkloads =
    [
        ("ascii-compact", 10), ("fourbyte-compact", 10), ("bmp-escaped", 10), ("edge-w", 10), ("near-budget-padded", 10),
        ("late-problems-100-fields", 100), ("normal-5-fields", 10),
    ];

    /// <summary>
    /// Listener-free samples: after `warmup` calls, `iterations` samples, each the total allocation of `calls` consecutive
    /// ParseList calls on this thread (the probe's lifetimes: earlier outcomes dropped, the last kept until the next sample).
    /// </summary>
    public static object Samples(string workload, int calls, int warmup, int iterations, int maxProblems)
    {
        var body = Workloads.Build(workload);
        var fields = Workloads.FieldsOf(body);
        for (var i = 0; i < warmup; i++)
        {
            _ = Codec.ParseList(fields, "fields", maxProblems);
        }

        var samples = new long[iterations];
        RequirementFieldListOutcome? kept = null;
        for (var it = 0; it < iterations; it++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var call = 0; call < calls; call++)
            {
                var outcome = Codec.ParseList(fields, "fields", maxProblems);
                if (call == calls - 1)
                {
                    kept = outcome;
                }
            }

            samples[it] = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        GC.KeepAlive(kept);
        return new
        {
            kind = "samples", workload, calls, maxProblems, warmup, iterations, httpBodyBytes = body.Length, codecInputBytes = fields.Length,
            succeeded = kept!.Succeeded, problems = kept.Problems.Length, fields = kept.Fields.Length,
            runtime = RuntimeInformation.FrameworkDescription, arch = RuntimeInformation.ProcessArchitecture.ToString(), os = RuntimeInformation.OSDescription,
            tieredCompilation = System.Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "default", samples,
        };
    }

    /// <summary>One workload, a sequence of `calls` ParseList calls per iteration with the probe's lifetimes.</summary>
    public static object Single(string workload, int calls, int maxProblems = 10)
    {
        var warmup = int.TryParse(System.Environment.GetEnvironmentVariable("T01_WARMUP"), out var w) ? w : Warmup;
        var body = Workloads.Build(workload);
        var fields = Workloads.FieldsOf(body);
        for (var i = 0; i < warmup; i++)
        {
            _ = Codec.ParseList(fields, "fields", maxProblems);
        }

        using var gc = new GcListener();
        Collect();
        var baseline = GC.GetTotalMemory(true);
        var process = Process.GetCurrentProcess();
        var cpu0 = process.TotalProcessorTime;
        var counts0 = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        var pause0 = GC.GetTotalPauseDuration();
        var perCall = new List<long>();
        var wall = new List<double>();
        var retained = new List<long>();
        var committed = new List<long>();
        var succeeded = false;
        var problems = 0;
        gc.Start();
        for (var it = 0; it < Iterations; it++)
        {
            RequirementFieldListOutcome? kept = null;
            for (var call = 0; call < calls; call++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var watch = Stopwatch.StartNew();
                var outcome = Codec.ParseList(fields, "fields", maxProblems);
                watch.Stop();
                perCall.Add(GC.GetAllocatedBytesForCurrentThread() - before);
                wall.Add(watch.Elapsed.TotalMilliseconds);
                succeeded = outcome.Succeeded;
                problems = outcome.Problems.Length;
                // Lifetimes: a synthetic fingerprint call (3 calls) and the validator's call are dropped; the handler's is kept.
                if (call == calls - 1)
                {
                    kept = outcome;
                }
            }

            retained.Add(GC.GetTotalMemory(true) - baseline);
            committed.Add(GC.GetGCMemoryInfo().TotalCommittedBytes);
            GC.KeepAlive(kept);
        }

        gc.Stop(); // confirmation review m4: the peak-live window ends before the retention measurement below
        // R-1: two-point retention (outcome alive vs released) and the computed size of the outcome's object graph.
        var held = Codec.ParseList(fields, "fields", maxProblems);
        var alive = GC.GetTotalMemory(true);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var alivePromoted = GC.GetGCMemoryInfo(GCKind.FullBlocking).PromotedBytes;
        var computed = held.Succeeded ? OutcomeSize(held) : 0;
        GC.KeepAlive(held);
        held = null;
        var released = GC.GetTotalMemory(true);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var releasedPromoted = GC.GetGCMemoryInfo(GCKind.FullBlocking).PromotedBytes;
        process.Refresh();
        return new
        {
            kind = "single", workload, calls, wireBytes = body.Length, fieldsBytes = fields.Length, succeeded, problems,
            allocatedPerCallBytes = Stats(perCall), cumulativePerIterationBytes = perCall.Sum() / Iterations, retainedAfterIterationBytes = Stats(retained),
            wallMsPerCall = Stats(wall), cpuMsPerIteration = (process.TotalProcessorTime - cpu0).TotalMilliseconds / Iterations,
            throughputMBps = fields.Length / 1e6 / (wall.Average() / 1000),
            gcCollections = new { gen0 = GC.CollectionCount(0) - counts0.Item1, gen1 = GC.CollectionCount(1) - counts0.Item2, gen2 = GC.CollectionCount(2) - counts0.Item3 },
            gcPauseMsTotal = (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds,
            maxPostGcHeapBytes = gc.MaxPostGcHeap, maxPromotedBytes = gc.MaxPromoted, lohAllocatedSampledBytes = gc.LohSampled, gcCommittedMaxBytes = committed.Max(),
            workingSetMaxSampledBytes = gc.MaxWorkingSetSampled, iterations = Iterations, warmup, maxProblems,
            retainedTwoPointBytes = alive - released, retainedPromotedTwoPointBytes = alivePromoted - releasedPromoted, retainedComputedBytes = computed,
            tieredCompilation = System.Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "default",
        };
    }

    /// <summary>Allocation attribution: sampled allocation by type, and allocation of each codec stage measured alone.</summary>
    public static object Attribution(string workload)
    {
        var body = Workloads.Build(workload);
        var fields = Workloads.FieldsOf(body);
        for (var i = 0; i < Warmup; i++)
        {
            _ = Codec.ParseList(fields, "fields", 10);
        }

        Collect();
        using var gc = new GcListener();
        gc.Start();
        var total = Allocated(() => Codec.ParseList(fields, "fields", 10));
        gc.Stop();

        var stages = new Dictionary<string, long>
        {
            ["total ParseList"] = total,
            ["JsonDocument.Parse (depth 5)"] = Allocated(() => { using var d = JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }); }),
            ["decode every string value (GetString)"] = Allocated(() => { using var d = JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }); Walk(d.RootElement, decode: true, names: false); })
                - Allocated(() => { using var d = JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }); }),
            ["decode every property name (property.Name)"] = Allocated(() => { using var d = JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }); Walk(d.RootElement, decode: false, names: true); })
                - Allocated(() => { using var d = JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }); }),
        };

        // Domain text rules over every text member with its own kind (the same calls the codec makes).
        var texts = new List<(TextMember, string)>();
        using (var d = JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }))
        {
            foreach (var f in d.RootElement.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                Add(texts, f, "fieldKey", TextMember.FieldKey);
                Add(texts, f, "label", TextMember.Label);
                Add(texts, f, "helpText", TextMember.HelpText);
                if (f.TryGetProperty("config", out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array)
                {
                    foreach (var opt in o.EnumerateArray())
                    {
                        Add(texts, opt, "value", TextMember.OptionValue);
                        Add(texts, opt, "label", TextMember.OptionLabel);
                    }
                }
            }
        }

        stages["RequirementFieldRules.CheckText (all text members)"] = Allocated(() => { foreach (var (m, t) in texts) { _ = RequirementFieldRules.CheckText(m, t, out _); } });
        stages["  of which TrimW"] = Allocated(() => { foreach (var (m, t) in texts) { if (m is TextMember.Label or TextMember.OptionLabel or TextMember.HelpText) { _ = RequirementFieldRules.TrimW(t); } } });
        stages["PROTOTYPE O-1: allocation-free TrimW"] = Allocated(() => { foreach (var (m, t) in texts) { if (m is TextMember.Label or TextMember.OptionLabel or TextMember.HelpText) { _ = Prototype.TrimW(t); } } });
        stages["PROTOTYPE O-2: loop-based AllW + control scan"] = Allocated(() => { foreach (var (m, t) in texts) { _ = Prototype.AllW(t); _ = Prototype.HasControl(t); } });
        var disagreements = texts.Count(t => !string.Equals(Prototype.TrimW(t.Item2), RequirementFieldRules.TrimW(t.Item2), StringComparison.Ordinal));
        stages["PROTOTYPE TrimW disagreements with production (count)"] = disagreements;
        stages["  of which NFC Normalize"] = Allocated(() => { foreach (var (m, t) in texts) { if (m is TextMember.Label or TextMember.OptionLabel or TextMember.HelpText) { _ = t.Normalize(System.Text.NormalizationForm.FormC); } } });

        var outcome = Codec.ParseList(fields, "fields", 10);
        if (outcome.Succeeded)
        {
            var writer = typeof(RequirementFieldCodec).Assembly.GetType("DocRelay.Templates.Infrastructure.RequirementFields.CanonicalJson", throwOnError: true)!;
            var config = writer.GetMethod("Config", BindingFlags.Static | BindingFlags.NonPublic)!;
            var field = writer.GetMethod("Field", BindingFlags.Static | BindingFlags.NonPublic)!;
            stages["canonical writer (Config + Field per field)"] = Allocated(() =>
            {
                foreach (var v in outcome.Fields)
                {
                    var cfg = (string)config.Invoke(null, [v.Field.Config, null, null])!;
                    _ = field.Invoke(null, [v.Field, cfg]);
                }
            });
            stages["retained canonical strings (UTF-16 chars x 2)"] = outcome.Fields.Sum(static f => 2L * (f.CanonicalConfigJson.Length + f.CanonicalFieldJson.Length));
        }

        // Error paths as the codec builds them ($"{path}.{name}" per visited member), reconstructed for this input.
        stages["reconstructed: member path strings"] = Allocated(() => { using var d = JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }); Paths(d.RootElement); })
            - Allocated(() => { using var d = JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }); });
        stages["reconstructed: one Dictionary per object"] = Allocated(() => { using var d = JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }); Dictionaries(d.RootElement); })
            - Allocated(() => { using var d = JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }); });

        return new
        {
            kind = "attribution", workload, wireBytes = body.Length, fieldsBytes = fields.Length, succeeded = outcome.Succeeded,
            stagesBytes = stages,
            sampledByTypeBytes = gc.ByType.OrderByDescending(static kv => kv.Value).Take(15).ToDictionary(static kv => kv.Key, static kv => kv.Value),
            sampledTotalBytes = gc.ByType.Values.Sum(), lohAllocatedSampledBytes = gc.LohSampled,
            note = "stages are measured alone (not additive to the total in general); reconstructed rows mirror the codec's pattern; type samples are AllocationTick samples (~100 KB granularity).",
        };
    }

    /// <summary>`permits` worker threads, each performing the probe's two calls per request, 4 requests each.</summary>
    public static object Concurrency(string workload, int permits)
    {
        var body = Workloads.Build(workload);
        var fields = Workloads.FieldsOf(body);
        for (var i = 0; i < Warmup; i++)
        {
            _ = Codec.ParseList(fields, "fields", 10);
        }

        Collect();
        using var gc = new GcListener();
        var process = Process.GetCurrentProcess();
        var cpu0 = process.TotalProcessorTime;
        var pause0 = GC.GetTotalPauseDuration();
        var gen2 = GC.CollectionCount(2);
        var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
        const int RequestsPerWorker = 4;
        long maxCommitted = 0;
        gc.Start();
        var watch = Stopwatch.StartNew();
        var workers = Enumerable.Range(0, permits).Select(_ => new Thread(() =>
        {
            for (var r = 0; r < RequestsPerWorker; r++)
            {
                var validator = Codec.ParseList(fields, "fields", 10);
                validator = null;
                var handler = Codec.ParseList(fields, "fields", 10);
                var committed = GC.GetGCMemoryInfo().TotalCommittedBytes;
                long seen;
                while (committed > (seen = Interlocked.Read(ref maxCommitted)) && Interlocked.CompareExchange(ref maxCommitted, committed, seen) != seen)
                {
                }

                GC.KeepAlive(handler);
                GC.KeepAlive(validator);
            }
        })).ToList();
        workers.ForEach(static t => t.Start());
        workers.ForEach(static t => t.Join());
        watch.Stop();
        gc.Stop();
        process.Refresh();
        var requests = permits * RequestsPerWorker;
        return new
        {
            kind = "concurrency", workload, permits, requests, wireBytes = body.Length,
            wallMs = watch.Elapsed.TotalMilliseconds, requestsPerSecond = requests / watch.Elapsed.TotalSeconds,
            cpuMs = (process.TotalProcessorTime - cpu0).TotalMilliseconds,
            allocatedTotalBytes = GC.GetTotalAllocatedBytes(precise: true) - alloc0,
            gen2Collections = GC.CollectionCount(2) - gen2, gcPauseMsTotal = (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds,
            maxPostGcHeapBytes = gc.MaxPostGcHeap, gcCommittedMaxBytes = maxCommitted, workingSetMaxSampledBytes = gc.MaxWorkingSetSampled,
        };
    }

    /// <summary>R-1: size of the outcome's distinct objects (strings by identity, records, arrays), 64-bit layout.</summary>
    private static long OutcomeSize(RequirementFieldListOutcome outcome)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        long size = 0;
        long Str(string? s) => s is null || !seen.Add(s) ? 0 : 22 + (2L * s.Length) + 7 & ~7L;
        long Obj(object o, long bytes) => seen.Add(o) ? bytes : 0;
        size += Obj(outcome, 48) + 24 + (8L * outcome.Fields.Length) + 7 & ~7L;
        foreach (var v in outcome.Fields)
        {
            size += Obj(v, 48) + Str(v.TypeWireValue) + Str(v.CanonicalConfigJson) + Str(v.CanonicalFieldJson);
            var f = v.Field;
            size += Obj(f, 56) + Str(f.FieldKey) + Str(f.Label) + Str(f.HelpText);
            switch (f.Config)
            {
                case SingleChoiceFieldConfig c:
                    size += Obj(c, 24) + (24 + (8L * c.Options.Length) + 7 & ~7L);
                    foreach (var o in c.Options)
                    {
                        size += Obj(o, 32) + Str(o.Value) + Str(o.Label);
                    }

                    break;
                case FileFieldConfig file:
                    size += Obj(file, 32) + (24 + (8L * file.AllowedMime.Length) + 7 & ~7L);
                    break;
                default:
                    size += Obj(f.Config, 48);
                    break;
            }
        }

        return size;
    }

    /// <summary>R-3: allocation of the first and the second JsonDocument.Parse of a workload in a fresh process.</summary>
    public static object Pooled(string workload)
    {
        var fields = Workloads.FieldsOf(Workloads.Build(workload));
        long Measure1()
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            using (JsonDocument.Parse(fields, new JsonDocumentOptions { MaxDepth = 5 }))
            {
            }

            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        var first = Measure1();
        var second = Measure1();
        return new { kind = "pooled", workload, fieldsBytes = fields.Length, firstParseAllocatedBytes = first, secondParseAllocatedBytes = second };
    }

    /// <summary>R-6: today's behaviour of the public Domain rules on an interior/trailing unpaired surrogate.</summary>
    public static object Surrogate()
    {
        var input = "a" + (char)0xD800;
        var violation = RequirementFieldRules.CheckText(TextMember.Label, input, out var canonical);
        string prototype;
        try
        {
            prototype = string.Join(",", Prototype.TrimW(input).Normalize(System.Text.NormalizationForm.FormC).Select(static c => ((int)c).ToString("x4")));
        }
        catch (Exception ex)
        {
            prototype = "throws " + ex.GetType().Name;
        }

        return new
        {
            kind = "surrogate", productionViolation = violation.ToString(),
            productionCanonical = string.Join(",", canonical.Select(static c => ((int)c).ToString("x4"))),
            productionTrimW = string.Join(",", RequirementFieldRules.TrimW(input).Select(static c => ((int)c).ToString("x4"))),
            prototypeTrimWThenNfc = prototype,
        };
    }

    private static void Add(List<(TextMember, string)> texts, JsonElement e, string name, TextMember member)
    {
        if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
        {
            texts.Add((member, v.GetString()!));
        }
    }

    private static void Walk(JsonElement e, bool decode, bool names)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    if (names)
                    {
                        _ = p.Name;
                    }

                    Walk(p.Value, decode, names);
                }

                break;
            case JsonValueKind.Array:
                foreach (var x in e.EnumerateArray())
                {
                    Walk(x, decode, names);
                }

                break;
            case JsonValueKind.String when decode:
                _ = e.GetString();
                break;
        }
    }

    private static void Paths(JsonElement root)
    {
        var i = 0;
        foreach (var f in root.EnumerateArray())
        {
            var path = $"fields[{i++}]";
            foreach (var p in new[] { "fieldKey", "label", "helpText", "isRequired", "position", "type", "config" })
            {
                _ = $"{path}.{p}";
            }

            var cfg = $"{path}.config";
            foreach (var p in new[] { "schemaVersion", "options" })
            {
                _ = $"{cfg}.{p}";
            }

            if (f.TryGetProperty("config", out var c) && c.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array)
            {
                var j = 0;
                foreach (var unused in o.EnumerateArray())
                {
                    var op = $"{cfg}.options[{j++}]";
                    _ = $"{op}.value";
                    _ = $"{op}.label";
                }
            }
        }
    }

    private static void Dictionaries(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var d = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var p in e.EnumerateObject())
                {
                    d.TryAdd(p.Name, p.Value);
                    Dictionaries(p.Value);
                }

                break;
            case JsonValueKind.Array:
                foreach (var x in e.EnumerateArray())
                {
                    Dictionaries(x);
                }

                break;
        }
    }

    private static long Allocated(Action action)
    {
        action(); // warm
        Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static void Collect()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static object Stats(List<long> v) => new { min = v.Min(), median = v.Order().ElementAt(v.Count / 2), max = v.Max() };

    private static object Stats(List<double> v) => new { min = Math.Round(v.Min(), 2), median = Math.Round(v.Order().ElementAt(v.Count / 2), 2), max = Math.Round(v.Max(), 2) };
}

/// <summary>In-process runtime events: GC heap statistics after each GC and sampled allocations by type and heap.</summary>
internal sealed class GcListener : EventListener
{
    private Thread? _sampler;
    private long _maxWorkingSet;

    /// <summary>Process working set sampled every 5 ms while started (Process.PeakWorkingSet64 is not available on macOS).</summary>
    public long MaxWorkingSetSampled => Interlocked.Read(ref _maxWorkingSet);

    private volatile bool _on;
    private long _maxPostGcHeap;
    private long _maxPromoted;

    /// <summary>R-2: the largest promoted (surviving, live) size reported after a GC during the window.</summary>
    public long MaxPromoted => Interlocked.Read(ref _maxPromoted);
    private long _lohSampled;
    private readonly Dictionary<string, long> _byType = [];

    public long MaxPostGcHeap => Interlocked.Read(ref _maxPostGcHeap);

    public long LohSampled => Interlocked.Read(ref _lohSampled);

    public Dictionary<string, long> ByType
    {
        get
        {
            lock (_byType)
            {
                return new Dictionary<string, long>(_byType);
            }
        }
    }

    public void Start()
    {
        _on = true;
        _sampler = new Thread(() =>
        {
            while (_on)
            {
                var ws = System.Environment.WorkingSet;
                long seen;
                while (ws > (seen = Interlocked.Read(ref _maxWorkingSet)) && Interlocked.CompareExchange(ref _maxWorkingSet, ws, seen) != seen)
                {
                }

                Thread.Sleep(5);
            }
        }) { IsBackground = true };
        _sampler.Start();
    }

    public void Stop()
    {
        _on = false;
        _sampler?.Join();
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
        {
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1); // GC keyword: GCHeapStats, GCAllocationTick
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (!_on || e.Payload is null)
        {
            return;
        }

        if (e.EventName?.StartsWith("GCHeapStats", StringComparison.Ordinal) == true)
        {
            long total = 0;
            foreach (var name in new[] { "GenerationSize0", "GenerationSize1", "GenerationSize2", "GenerationSize3", "GenerationSize4" })
            {
                var i = e.PayloadNames!.IndexOf(name);
                if (i >= 0)
                {
                    total += Convert.ToInt64(e.Payload[i]);
                }
            }

            long seen;
            while (total > (seen = Interlocked.Read(ref _maxPostGcHeap)) && Interlocked.CompareExchange(ref _maxPostGcHeap, total, seen) != seen)
            {
            }

            long promoted = 0;
            foreach (var name in new[] { "TotalPromotedSize0", "TotalPromotedSize1", "TotalPromotedSize2", "TotalPromotedSize3", "TotalPromotedSize4" })
            {
                var i = e.PayloadNames!.IndexOf(name);
                if (i >= 0)
                {
                    promoted += Convert.ToInt64(e.Payload[i]);
                }
            }

            while (promoted > (seen = Interlocked.Read(ref _maxPromoted)) && Interlocked.CompareExchange(ref _maxPromoted, promoted, seen) != seen)
            {
            }
        }
        else if (e.EventName?.StartsWith("GCAllocationTick", StringComparison.Ordinal) == true)
        {
            var amount = Convert.ToInt64(e.Payload[e.PayloadNames!.IndexOf(e.PayloadNames.Contains("AllocationAmount64") ? "AllocationAmount64" : "AllocationAmount")]);
            var kind = Convert.ToInt32(e.Payload[e.PayloadNames.IndexOf("AllocationKind")]);
            var type = e.PayloadNames.Contains("TypeName") ? e.Payload[e.PayloadNames.IndexOf("TypeName")]?.ToString() ?? "?" : "?";
            if (kind == 1)
            {
                Interlocked.Add(ref _lohSampled, amount);
            }

            lock (_byType)
            {
                _byType[type] = _byType.GetValueOrDefault(type) + amount;
            }
        }
    }
}
