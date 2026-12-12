using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DocRelay.IntegrationTests.Templates;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Tm81NativeCalibrationDiagnosticCollection
{
    public const string Name = "DIAGNOSTIC ONLY: TM-81 native calibration (serial)";
}

/// <summary>
/// DIAGNOSTIC ONLY - NEVER MERGE, NEVER CHERRY-PICK (branch diagnostic/t01-t03-native-x64-calibration; T01-T03 owner
/// decision D2). Runs the existing, unchanged harness `calibrate` mode (the approved protocol: for each of the 21 TM-81
/// rows, 3 fresh processes x 10 warm-up calls x 10 warmed samples) once on the CI runner, then reports the 63 JSONL
/// lines as this test's skip reason. Reason: `dotnet test` on Microsoft Testing Platform prints nothing for passing
/// tests and does print skip reasons, so a skip is the only output channel of the existing workflow; it is not a
/// failure and changes no TM-81 assertion. A harness failure or a wrong line count fails this test (the protocol could
/// not run). Synthetic data only.
/// </summary>
[Collection(Tm81NativeCalibrationDiagnosticCollection.Name)]
public sealed class Tm81NativeCalibrationDiagnostic
{
    [Fact]
    public async Task Native_calibration_samples_reported_as_skip_reason()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = HarnessPath();
        var output = Path.Combine(Path.GetTempPath(), $"t0103-native-calibration-{Guid.NewGuid():N}.jsonl");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        start.ArgumentList.Add(harness);
        start.ArgumentList.Add("calibrate");
        start.ArgumentList.Add(output);
        var clock = Stopwatch.StartNew();
        using (var child = Process.Start(start)!)
        {
            var error = child.StandardError.ReadToEndAsync(ct);
            var stdout = child.StandardOutput.ReadToEndAsync(ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(12));
            try
            {
                await child.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                child.Kill(entireProcessTree: true);
                Assert.Fail("the calibration did not finish within 12 minutes");
            }

            await stdout;
            Assert.True(child.ExitCode == 0, $"calibration exited with {child.ExitCode}: {await error}");
        }

        var lines = (await File.ReadAllLinesAsync(output, ct)).Where(static l => l.Length > 0).ToArray();
        File.Delete(output);
        Assert.Equal(63, lines.Length);
        var cpu = File.Exists("/proc/cpuinfo")
            ? (await File.ReadAllLinesAsync("/proc/cpuinfo", ct)).FirstOrDefault(static l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim()
            : null;
        var header = JsonSerializer.Serialize(new
        {
            kind = "t0103-native-calibration-provenance",
            runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
            arch = RuntimeInformation.ProcessArchitecture.ToString(), cpu, processors = Environment.ProcessorCount,
            serverGc = GCSettings.IsServerGC, latencyMode = GCSettings.LatencyMode.ToString(),
            runnerOs = Environment.GetEnvironmentVariable("RUNNER_OS"), runnerArch = Environment.GetEnvironmentVariable("RUNNER_ARCH"),
            imageOs = Environment.GetEnvironmentVariable("ImageOS"), imageVersion = Environment.GetEnvironmentVariable("ImageVersion"),
            sha = Environment.GetEnvironmentVariable("GITHUB_SHA"), runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            calibrationSeconds = Math.Round(clock.Elapsed.TotalSeconds, 1), lines = lines.Length,
            sha256OfLines = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)))),
        });
        Assert.Skip("DIAGNOSTIC OUTPUT, NOT A FAILURE (T01-T03 D2)\nT01CAL " + header + "\n" + string.Join("\n", lines.Select(static l => "T01CAL " + l)));
    }

    private static string HarnessPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DocRelay.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var configuration = typeof(Tm81NativeCalibrationDiagnostic).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyConfigurationAttribute), false)
            .Cast<System.Reflection.AssemblyConfigurationAttribute>().Single().Configuration;
        var path = Path.Combine(directory.FullName, "tests", "DocRelay.Templates.MemoryCharacterization", "bin", configuration, "net10.0",
            "DocRelay.Templates.MemoryCharacterization.dll");
        Assert.True(File.Exists(path), $"the characterization harness is not built at {path}");
        return path;
    }
}
