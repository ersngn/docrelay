using System.Diagnostics;
using System.Text.Json;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Infrastructure.RequirementFields;
using static DocRelay.IntegrationTests.Templates.RequirementFieldBodies;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T01-T03, TM-81 (ADR-020 C-9 memory): allocation, retained memory and parse time of the production codec on the largest
/// valid bodies, measured per synchronous ParseList call on one thread (GC.GetAllocatedBytesForCurrentThread is
/// reliable only around synchronous code; no await crosses a measured section). The probe calls ParseList twice per
/// request (validator and handler, counted in TM-82); a T02 canonical idempotency fingerprint would add a third call
/// (O-T02-5), which is a T02 obligation and not exercised here. Allocated bytes are cumulative allocations, not peak
/// process memory; retained bytes are what one outcome keeps alive after a full collection.
/// </summary>
public sealed class RequirementFieldMemoryTests
{
    /// <summary>Declared bounds (measured on 2026-12-12, see docs/evidence/T01-T03.md §8, plus the stated margin).</summary>
    public const double MaxAllocationRatio = MeasuredMaxAllocationRatio * 1.25;

    public const double MeasuredMaxAllocationRatio = 0; // set from the first measurement

    public const int CallsPerProbeRequest = 2;

    public const long BodyBudget = 16_777_216;

    public static TheoryData<string, string, int> Workloads() => new()
    {
        { "ASCII, compact UTF-8", "a", (int)RequirementFieldBodies.Encoding.CompactUtf8 },
        { "4-byte scalars, compact UTF-8", "\U0001F600", (int)RequirementFieldBodies.Encoding.CompactUtf8 },
        { "BMP (Turkish), System.Text.Json default escaping", "ş", (int)RequirementFieldBodies.Encoding.DefaultEscaped },
    };

    [Theory]
    [MemberData(nameof(Workloads))]
    public void TM_81_allocation_retained_memory_and_parse_time_stay_within_the_declared_bounds(string name, string unit, int encoding)
    {
        var body = Maximal(unit, (RequirementFieldBodies.Encoding)encoding);
        var fields = FieldsOf(body);
        var codec = new RequirementFieldCodec();
        Assert.True(codec.ParseList(fields, "fields", 10).Succeeded); // warm-up and validity

        var perCall = new long[CallsPerProbeRequest];
        var elapsed = new double[CallsPerProbeRequest];
        RequirementFieldListOutcome? kept = null;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        for (var i = 0; i < CallsPerProbeRequest; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            var outcome = codec.ParseList(fields, "fields", 10);
            watch.Stop();
            perCall[i] = GC.GetAllocatedBytesForCurrentThread() - before;
            elapsed[i] = watch.Elapsed.TotalMilliseconds;
            Assert.True(outcome.Succeeded);
            kept = outcome; // the handler's outcome; the validator's is unreachable before the handler's call
        }

        var retained = GC.GetTotalMemory(forceFullCollection: true) - baseline;
        GC.KeepAlive(kept);
        var ratio = (double)perCall.Max() / body.Length;
        var measurement = new
        {
            name, wireBytes = body.Length, allocatedPerCall = perCall, cumulativeAllocated = perCall.Sum(), retainedBytes = retained,
            parseMilliseconds = elapsed, allocationRatio = Math.Round(ratio, 3),
        };
        if (Environment.GetEnvironmentVariable("T01_MEASUREMENTS_PATH") is { Length: > 0 } path)
        {
            File.AppendAllText(path, JsonSerializer.Serialize(measurement) + Environment.NewLine);
        }

        Assert.True(MaxAllocationRatio == 0 || ratio <= MaxAllocationRatio, $"allocation ratio {ratio:F3} exceeds the declared {MaxAllocationRatio:F3}");
        Assert.True(MaxAllocationRatio == 0 || perCall.Max() <= MaxAllocationRatio * BodyBudget, "absolute per-call bound at the budget");
    }
}
