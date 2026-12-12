using System.Diagnostics;
using System.Text.Json;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T01-T03, TM-81 (ADR-020 C-9 memory), owner-approved protocol of the T01-T03 evidence §8.15 with the §8.16
/// completions. Each (workload, call count) runs in a FRESH child process of the characterization harness (the same
/// measurement code as calibration, no event listener, 10 warm-up calls, then 10 samples). Each sample is the
/// thread-allocated bytes of `calls` consecutive synchronous ParseList calls. EVERY sample is asserted against a fixed,
/// committed, workload-specific absolute bound and its per-codec-input-byte ratio. Codec input = the fields slice the
/// codec receives (HTTP body minus the 11-byte compact envelope); these are codec-only figures, not request-level (HTTP)
/// figures. Bounds are never regenerated here and never raised to make a run pass: a failure is escalated (§8.16 m-9).
/// No wall-clock threshold and no forced collection: retention is TM-81R (RequirementFieldRetentionTests).
/// </summary>
public sealed class RequirementFieldMemoryTests
{
    /// <summary>
    /// FINAL bounds (owner decision D2, T01-T03 evidence §8.20), unchanged since 1331545: calibrated locally on .NET 10.0.15 Arm64 macOS at 0749dfe
    /// (T01-T03 evidence data file tm81-calibration-0749dfe.jsonl: 3 processes x 10 samples per row). Bound = ceil(maximum
    /// sample x 1.04); margin 4% = max(largest spread 0.052%, tier floor 3.8%) rounded up to a whole percent (cap 15%).
    /// Confirmed on the candidate 4f5abf3 (tm81-calibration-4f5abf3.jsonl; `src/` identical to 0749dfe): every one of its 630
    /// samples is within these bounds (largest maximum difference +31 491 B, 0.04%; largest spread 0.065%), so the
    /// committed constants are kept and none is raised. Confirmed unchanged by the native Linux x64 .NET 10.0.16
    /// calibration on the CI runner (diagnostic run 48959496821: 630 samples, none above its bound, smallest headroom
    /// 3.969%, largest spread 0.042%) and by Linux arm64, emulated Linux x64 and macOS 10.0.16 calibrations (§8.19). Any
    /// future change needs a reviewed calibration commit; a failure is escalated, never absorbed by raising a bound.
    /// </summary>
    public static TheoryData<string, int, int, int, long> Bounds() => new()
    {
        // workload, calls, maxProblems, codec input bytes, absolute bound (bytes for all `calls` calls)
        { "ascii-compact", 1, 10, 2877691, 38395195 },
        { "ascii-compact", 2, 10, 2877691, 76790389 },
        { "ascii-compact", 3, 10, 2877691, 115158968 },
        { "fourbyte-compact", 1, 10, 10575691, 64332953 },
        { "fourbyte-compact", 2, 10, 10575691, 128665905 },
        { "fourbyte-compact", 3, 10, 10575691, 192990379 },
        { "bmp-escaped", 1, 10, 15707691, 38390361 },
        { "bmp-escaped", 2, 10, 15707691, 76775854 },
        { "bmp-escaped", 3, 10, 15707691, 115202539 },
        { "edge-w", 1, 10, 2150391, 33709654 },
        { "edge-w", 2, 10, 2150391, 67420563 },
        { "edge-w", 3, 10, 2150391, 101126605 },
        { "near-budget-padded", 1, 10, 16777141, 38390361 },
        { "near-budget-padded", 2, 10, 16777141, 76772243 },
        { "near-budget-padded", 3, 10, 16777141, 115154416 },
        { "late-problems-100-fields", 1, 100, 2877391, 10217967 },
        { "late-problems-100-fields", 2, 100, 2877391, 20428696 },
        { "late-problems-100-fields", 3, 100, 2877391, 30640114 },
        { "normal-5-fields", 1, 10, 908, 27664 },
        { "normal-5-fields", 2, 10, 908, 55328 },
        { "normal-5-fields", 3, 10, 908, 82992 },
    };

    /// <summary>
    /// The outcome each workload must produce, so a broken workload cannot pass by measuring a cheap early failure
    /// (code review CR-3): fields accepted, or the number of problems.
    /// </summary>
    private static readonly Dictionary<string, (int Fields, int Problems)> ExpectedOutcome = new()
    {
        ["ascii-compact"] = (100, 0), ["fourbyte-compact"] = (100, 0), ["bmp-escaped"] = (100, 0), ["edge-w"] = (100, 0),
        ["near-budget-padded"] = (100, 0), ["late-problems-100-fields"] = (0, 100), ["normal-5-fields"] = (5, 0),
    };

    [Theory]
    [MemberData(nameof(Bounds))]
    public void TM_81_every_warmed_sample_stays_within_the_fixed_bound(string workload, int calls, int maxProblems, int codecInputBytes, long bound)
    {
        Assert.True(bound > 0 && codecInputBytes > 0, "bounds are positive constants (no fail-open sentinel)");
        var ratioBound = (double)bound / codecInputBytes;
        using var result = Run(workload, calls, maxProblems);
        var root = result.RootElement;
        // The child measured exactly what was asked, and the workload produced its expected outcome.
        Assert.Equal(workload, root.GetProperty("workload").GetString());
        Assert.Equal(calls, root.GetProperty("calls").GetInt32());
        Assert.Equal(maxProblems, root.GetProperty("maxProblems").GetInt32());
        Assert.Equal(10, root.GetProperty("warmup").GetInt32());
        Assert.Equal(10, root.GetProperty("iterations").GetInt32());
        Assert.Equal("default", root.GetProperty("tieredCompilation").GetString()); // the calibrated configuration
        var expected = ExpectedOutcome[workload];
        Assert.Equal(expected.Problems == 0, root.GetProperty("succeeded").GetBoolean());
        Assert.Equal(expected.Fields, root.GetProperty("fields").GetInt32());
        Assert.Equal(expected.Problems, root.GetProperty("problems").GetInt32());
        Assert.Equal(codecInputBytes, root.GetProperty("codecInputBytes").GetInt32()); // the denominator is pinned
        var samples = root.GetProperty("samples").EnumerateArray().Select(static s => s.GetInt64()).ToArray();
        Assert.Equal(10, samples.Length);
        var report = $"{workload} x{calls} on {root.GetProperty("runtime").GetString()} {root.GetProperty("arch").GetString()}: "
            + $"samples [{string.Join(", ", samples)}], bound {bound} (ratio {ratioBound:F3} per codec input byte)";
        TestContext.Current.SendDiagnosticMessage(report);
        foreach (var sample in samples)
        {
            Assert.True(sample > 0, report);
            Assert.True(sample <= bound, $"sample {sample} exceeds the fixed bound. {report}");
            Assert.True((double)sample / codecInputBytes <= ratioBound, $"ratio exceeds the fixed bound. {report}");
        }
    }

    /// <summary>Runs the harness's listener-free `samples` mode in a fresh process (fails, never skips, if it is missing).</summary>
    private static JsonDocument Run(string workload, int calls, int maxProblems)
    {
        var harness = HarnessPath();
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var argument in new[] { harness, "samples", workload, calls.ToString(), "10", "10", maxProblems.ToString() })
        {
            start.ArgumentList.Add(argument);
        }

        // The bounds were calibrated under the runtime defaults (§8.15): JIT and GC tuning inherited from the caller's
        // environment would measure a different configuration, so it is removed from the child (review m-4).
        foreach (var key in start.Environment.Keys.Where(static k => IsRuntimeTuning(k)).ToList())
        {
            start.Environment.Remove(key);
        }

        using var child = Process.Start(start)!;
        var error = child.StandardError.ReadToEndAsync();
        var output = child.StandardOutput.ReadToEndAsync();
        // Bounded: a hung harness fails the test instead of stalling the run (CR-6, security n-3).
        if (!child.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            child.Kill(entireProcessTree: true);
            Assert.Fail($"the harness did not finish within 5 minutes: {workload} x{calls}");
        }

        child.WaitForExit(); // drains the redirected streams
        Assert.True(child.ExitCode == 0, $"harness exited with {child.ExitCode}: {error.Result}");
        return JsonDocument.Parse(output.Result);
    }

    private static bool IsRuntimeTuning(string key) =>
        (key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("COMPlus_", StringComparison.OrdinalIgnoreCase))
        && key[(key.IndexOf('_', StringComparison.Ordinal) + 1)..] is var setting
        && (setting.StartsWith("gc", StringComparison.OrdinalIgnoreCase) || setting.StartsWith("Tiered", StringComparison.OrdinalIgnoreCase)
            || setting.StartsWith("TC_", StringComparison.OrdinalIgnoreCase) || setting.StartsWith("ReadyToRun", StringComparison.OrdinalIgnoreCase)
            || setting.StartsWith("Jit", StringComparison.OrdinalIgnoreCase) || setting.StartsWith("OSR", StringComparison.OrdinalIgnoreCase));

    private static string HarnessPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DocRelay.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var configuration = typeof(RequirementFieldMemoryTests).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyConfigurationAttribute), false)
            .Cast<System.Reflection.AssemblyConfigurationAttribute>().Single().Configuration;
        var path = Path.Combine(directory.FullName, "tests", "DocRelay.Templates.MemoryCharacterization", "bin", configuration, "net10.0",
            "DocRelay.Templates.MemoryCharacterization.dll");
        Assert.True(File.Exists(path), $"the characterization harness is not built at {path}");
        return path;
    }
}
