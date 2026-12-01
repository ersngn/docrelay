using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using DocRelay.Spikes.StorageScanner.Fixtures;
using DocRelay.Spikes.StorageScanner.Spike;

[assembly: AssemblyFixture(typeof(ClamAvFixture))]

namespace DocRelay.Spikes.StorageScanner;

/// <summary>Real ClamAV (clamd INSTREAM) plus deterministic protocol fault injection. Synthetic and EICAR only.</summary>
public sealed class ScannerTests(ClamAvFixture clamav)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private ClamdScanner Real(TimeSpan? timeout = null) => new(new ClamdOptions(clamav.Host, clamav.Port, timeout ?? ClamdOptions.DefaultTimeout));

    private static ClamdScanner Against(FakeClamd fake, TimeSpan? timeout = null) => new(new ClamdOptions("127.0.0.1", fake.Port, timeout ?? TimeSpan.FromSeconds(5)));

    [Fact]
    public async Task Readiness_reports_the_engine_and_a_loaded_signature_database()
    {
        var readiness = await Real().CheckReadinessAsync(_ct);

        Assert.True(readiness.Ready, readiness.Failure?.ToString());
        Assert.StartsWith("ClamAV 1.5.5", readiness.Engine, StringComparison.Ordinal);
        Assert.True(readiness.SignatureVersion > 0, "signature database version");
        TestContext.Current.SendDiagnosticMessage($"scanner: {readiness.Engine}, signatures {readiness.SignatureVersion} ({readiness.SignatureDate})");
    }

    [Fact]
    public async Task A_synthetic_clean_fixture_is_clean()
    {
        var result = await Real().ScanAsync(Payloads.Clean("scanner"), _ct);
        Assert.Equal(ScanVerdict.Clean, result.Verdict);
        Assert.Null(result.Failure);
    }

    [Fact]
    public async Task The_eicar_test_file_is_detected()
    {
        var result = await Real().ScanAsync(Payloads.Eicar(), _ct);
        Assert.Equal(ScanVerdict.Infected, result.Verdict);
        Assert.Equal(FailureCode.Infected, result.Failure);
        Assert.Contains("Eicar", result.Signature, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_real_scan_that_exceeds_the_timeout_fails_closed()
    {
        // The largest allowed payload (exactly the canonical limit) so the bound, not the size check, decides.
        var result = await Real(TimeSpan.FromMilliseconds(1)).ScanAsync(Payloads.Clean("timeout", (int)SpikeLimits.MaxFileBytes), _ct);
        Assert.Equal(ScanVerdict.Failed, result.Verdict);
        Assert.Equal(FailureCode.ScanTimeout, result.Failure);
    }

    [Fact]
    public async Task A_hanging_scanner_times_out_within_the_bound()
    {
        await using var fake = FakeClamd.Hanging();
        var stopwatch = Stopwatch.StartNew();

        var result = await Against(fake, TimeSpan.FromMilliseconds(500)).ScanAsync(Payloads.Clean("hang"), _ct);

        Assert.Equal(FailureCode.ScanTimeout, result.Failure);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task Caller_cancellation_fails_closed()
    {
        await using var fake = FakeClamd.Hanging();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        var result = await Against(fake, TimeSpan.FromSeconds(30)).ScanAsync(Payloads.Clean("cancel"), cts.Token);

        Assert.Equal(ScanVerdict.Failed, result.Verdict);
        Assert.Equal(FailureCode.ScanCancelled, result.Failure);
    }

    [Fact]
    public async Task An_unavailable_scanner_fails_closed()
    {
        var scanner = new ClamdScanner(new ClamdOptions("127.0.0.1", 9, TimeSpan.FromSeconds(2)));

        var scan = await scanner.ScanAsync(Payloads.Clean("unavailable"), _ct);
        var readiness = await scanner.CheckReadinessAsync(_ct);

        Assert.Equal(FailureCode.ScannerUnavailable, scan.Failure);
        Assert.False(readiness.Ready);
        Assert.Equal(FailureCode.ScannerUnavailable, readiness.Failure);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage\0")]
    [InlineData("stream: MAYBE\0")]
    [InlineData("stream: OK")] // not NUL-terminated: an incomplete response
    [InlineData("stream: O")]
    [InlineData("stream: OK EXTRA\0")]
    [InlineData("stream: ERROR\0")]
    [InlineData("INSTREAM size limit exceeded. ERROR\0")]
    [InlineData("stream:  FOUND\0")]
    [InlineData("other: OK\0")]
    [InlineData("stream: OK\0stream: OK\0")]
    public async Task Malformed_unknown_or_incomplete_responses_fail_closed(string reply)
    {
        await using var fake = FakeClamd.Replying(reply);

        var result = await Against(fake).ScanAsync(Payloads.Clean("malformed"), _ct);

        Assert.Equal(ScanVerdict.Failed, result.Verdict);
        Assert.Equal(FailureCode.ScannerInvalidResponse, result.Failure);
    }

    [Fact]
    public async Task A_wrong_readiness_answer_is_not_ready()
    {
        await using var fake = FakeClamd.Replying("PANG\0");
        var readiness = await new ClamdScanner(new ClamdOptions("127.0.0.1", fake.Port, TimeSpan.FromSeconds(2))).CheckReadinessAsync(_ct);
        Assert.False(readiness.Ready);
        Assert.Equal(FailureCode.ScannerInvalidResponse, readiness.Failure);
    }

    [Fact]
    public async Task A_payload_over_the_bound_is_rejected_without_contacting_the_scanner()
    {
        await using var fake = FakeClamd.Replying("stream: OK\0");
        var scanner = new ClamdScanner(new ClamdOptions("127.0.0.1", fake.Port, TimeSpan.FromSeconds(2), MaxStreamBytes: 1024));

        var result = await scanner.ScanAsync(new byte[1025], _ct);

        Assert.Equal(FailureCode.TooLarge, result.Failure);
        Assert.Equal(0, fake.Connections);
    }

    [Fact]
    public void Default_bounds_match_the_architecture()
    {
        var options = new ClamdOptions("127.0.0.1", 3310, TimeSpan.FromSeconds(60));
        Assert.Equal(SpikeLimits.MaxFileBytes, options.MaxStreamBytes); // API spec: 25,000,000 bytes per file
        Assert.True(options.ChunkBytes <= 64 * 1024);
    }

    /// <summary>Security review H1: a scan limit that is hit must not come back as "stream: OK".</summary>
    [Fact]
    public async Task Exceeding_the_archive_recursion_limit_is_never_clean()
    {
        var nested = Encoding.ASCII.GetBytes("synthetic leaf");
        for (var depth = 0; depth < ClamAvFixture.MaxRecursion + 3; depth++)
        {
            nested = Zip(("inner.zip", nested));
        }

        var result = await Real().ScanAsync(nested, _ct);

        Assert.NotEqual(ScanVerdict.Clean, result.Verdict);
        TestContext.Current.SendDiagnosticMessage($"recursion limit: {result.Verdict} {result.Signature}");
    }

    [Fact]
    public async Task Exceeding_the_archive_file_count_limit_is_never_clean()
    {
        var entries = Enumerable.Range(0, ClamAvFixture.MaxFiles + 5).Select(i => ($"f{i}.txt", Encoding.ASCII.GetBytes($"synthetic {i}"))).ToArray();

        var result = await Real().ScanAsync(Zip(entries), _ct);

        Assert.NotEqual(ScanVerdict.Clean, result.Verdict);
    }

    [Fact]
    public void The_client_timeout_is_below_the_server_scan_time_limit()
    {
        // A client that waits longer than clamd's MaxScanTime could receive a limit-truncated answer.
        Assert.True(ClamdOptions.DefaultTimeout < ClamAvFixture.MaxScanTime, $"{ClamdOptions.DefaultTimeout} vs {ClamAvFixture.MaxScanTime}");
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClamdScanner(new ClamdOptions("127.0.0.1", 3310, Timeout.InfiniteTimeSpan)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClamdScanner(new ClamdOptions("127.0.0.1", 3310, TimeSpan.Zero)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClamdScanner(new ClamdOptions("127.0.0.1", 3310, TimeSpan.FromSeconds(5), ChunkBytes: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClamdScanner(new ClamdOptions("127.0.0.1", 3310, TimeSpan.FromSeconds(5), ChunkBytes: 128 * 1024)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClamdScanner(new ClamdOptions("127.0.0.1", 3310, TimeSpan.FromSeconds(5), MaxStreamBytes: 0)));
    }

    [Theory]
    [InlineData("stream: Foo.Bar_Baz-1 FOUND\0", "Foo.Bar_Baz-1")]
    [InlineData("stream: Heuristics.Limits.Exceeded.MaxRecursion FOUND\0", "Heuristics.Limits.Exceeded.MaxRecursion")]
    [InlineData("stream: YARA.rule_name{x}(1)+ FOUND\0", "YARA.rule_name{x}(1)+")]
    public async Task Real_world_signature_names_are_infected_not_failed(string reply, string signature)
    {
        await using var fake = FakeClamd.Replying(reply);
        var result = await Against(fake).ScanAsync(Payloads.Clean("signature-names"), _ct);
        Assert.Equal(ScanVerdict.Infected, result.Verdict);
        Assert.Equal(signature, result.Signature);
    }

    private static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(content);
            }
        }
        return buffer.ToArray();
    }

    [Fact]
    public async Task The_sandbox_container_runs_hardened_without_host_mounts()
    {
        var psi = new ProcessStartInfo("docker", ["inspect", clamav.ContainerId]) { RedirectStandardOutput = true };
        using var process = Process.Start(psi)!;
        var json = await process.StandardOutput.ReadToEndAsync(_ct);
        await process.WaitForExitAsync(_ct);
        using var doc = JsonDocument.Parse(json);
        var c = doc.RootElement[0];
        var host = c.GetProperty("HostConfig");

        Assert.Equal("1000:1000", c.GetProperty("Config").GetProperty("User").GetString());
        Assert.True(host.GetProperty("ReadonlyRootfs").GetBoolean());
        Assert.Contains("ALL", host.GetProperty("CapDrop").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("no-new-privileges", host.GetProperty("SecurityOpt").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(ClamAvFixture.MemoryLimitBytes, host.GetProperty("Memory").GetInt64());
        Assert.Equal(64, host.GetProperty("PidsLimit").GetInt64());
        Assert.Equal(0, c.GetProperty("Mounts").GetArrayLength());
        Assert.All(host.GetProperty("Tmpfs").EnumerateObject(), t => Assert.Contains("noexec", t.Value.GetString(), StringComparison.Ordinal));
        Assert.All(host.GetProperty("PortBindings").EnumerateObject().SelectMany(p => p.Value.EnumerateArray()), b => Assert.Equal("127.0.0.1", b.GetProperty("HostIp").GetString()));
        var networks = c.GetProperty("NetworkSettings").GetProperty("Networks").EnumerateObject().Select(n => n.Name).ToList();
        Assert.Single(networks);
        Assert.StartsWith("d01-scanner-", networks[0], StringComparison.Ordinal);
    }
}
