using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DocRelay.Spikes.StorageScanner.Fixtures;

/// <summary>
/// Runs <c>Browser/cors-probe.mjs</c> in real Chromium through the repository's pinned <c>playwright</c> package
/// (packages/ui). No new dependency. Node and the Playwright Chromium build are REQUIRED: their absence fails the
/// run (like Docker), it never skips. Scenarios (which contain bearer grants) are passed on stdin, never written
/// to a file; on timeout or cancellation the whole browser process tree is killed.
/// </summary>
public static partial class BrowserRunner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static async Task<IReadOnlyDictionary<string, BrowserResult>> RunAsync(string storageOrigin, IReadOnlyList<BrowserScenario> scenarios, CancellationToken ct)
    {
        var root = RepositoryRoot();
        var moduleRoot = Path.Combine(root, "packages", "ui");
        if (!Directory.Exists(Path.Combine(moduleRoot, "node_modules", "playwright")))
        {
            throw new InvalidOperationException("Playwright is not installed: run `pnpm install --frozen-lockfile` and `pnpm --filter @docrelay/ui exec playwright install chromium`.");
        }
        var script = Path.Combine(AppContext.BaseDirectory, "Browser", "cors-probe.mjs");
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOCRELAY_NODE") ?? "node", [script])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["PLAYWRIGHT_MODULE_ROOT"] = moduleRoot },
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("node could not be started");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new { storageOrigin, scenarios }, Json).AsMemory(), timeout.Token);
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"browser probe failed ({process.ExitCode}): {Redact(await stderr)}");
            }
            var results = JsonSerializer.Deserialize<List<BrowserResult>>(await stdout, Json) ?? [];
            return results.ToDictionary(r => r.Id);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    /// <summary>Browser errors can quote request URLs; presigned query strings are bearer credentials.</summary>
    private static string Redact(string text) => QueryString().Replace(text, "?<redacted>");

    [GeneratedRegex(@"\?[^\s""']*")]
    private static partial Regex QueryString();

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("DocRelay.slnx not found");
    }
}

public sealed record BrowserCookie(string Name, string Value, string Domain, string Path = "/");

public sealed record BrowserScenario(
    string Id,
    string Origin,
    string Url,
    string Method,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? Credentials = null,
    string? BodyBase64 = null,
    IReadOnlyList<string[]>? Form = null,
    string? FileBase64 = null,
    IReadOnlyList<BrowserCookie>? Cookies = null);

public sealed record SentRequest(string Method, Dictionary<string, string> Headers);

/// <summary>One storage request as Chromium's DevTools Network domain saw it.</summary>
public sealed record NetworkEvent(string Method, bool Preflight, int? Status, string? CorsError, bool Failed);

public sealed record BrowserResult(string Id, string Outcome, int? Status, Dictionary<string, string>? ReadableHeaders, string? Error, List<SentRequest> SentRequests, List<NetworkEvent> Network)
{
    public bool Blocked => Outcome == "blocked";

    /// <summary>The actual (non-preflight) request received an HTTP response from storage.</summary>
    public bool ActualRequestAnswered => Network.Any(n => !n.Preflight && n.Status is not null);

    /// <summary>
    /// The browser made a preflight and then refused to send the actual request: the actual request has no HTTP
    /// response and carries a CORS error (e.g. PreflightMissingAllowOriginHeader, MethodDisallowedByPreflightResponse).
    /// </summary>
    public bool NeverSentAfterPreflight =>
        Network.Any(n => n.Preflight) && !ActualRequestAnswered && Network.Any(n => !n.Preflight && n.CorsError is not null);

    /// <summary>A CORS "simple request": no preflight, the request went to storage, the response was hidden.</summary>
    public bool SentButUnreadable =>
        Blocked && !Network.Any(n => n.Preflight) && Network.Any(n => !n.Preflight && n.CorsError == "MissingAllowOriginHeader");
}
