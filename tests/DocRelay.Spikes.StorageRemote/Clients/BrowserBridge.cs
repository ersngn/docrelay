using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Security;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.Clients;

public enum BrowserOrigin
{
    /// <summary>https://allowed.docrelay-test.invalid (listed in the test bucket's CORS rule).</summary>
    Allowed,

    /// <summary>https://disallowed.docrelay-test.invalid (never listed).</summary>
    Disallowed,
}

/// <summary>One browser request from a test origin. The grant is held in memory and handed to the runner only over
/// its standard input.</summary>
public sealed record BrowserRequest(
    BrowserOrigin Origin,
    SensitiveGrant Grant,
    string Method,
    byte[]? Body,
    string? FileType,
    IReadOnlyDictionary<string, string> Headers,
    bool IncludeCredentials = false,
    bool SetAppCookie = false);

/// <summary>The sanitized browser outcome: no URL, no header values, no message text.</summary>
public sealed record BrowserResult(
    ProviderResponse Response,
    bool FetchSucceeded,
    bool SecureContext,
    IReadOnlyList<string> ExposedHeaderNames,
    IReadOnlyList<string> SentHeaderNames)
{
    public bool BlockedByBrowser => Response.Kind == ResponseKind.ProviderError && Response.ErrorCode == ErrorCodes.BrowserBlocked;
}

public interface IBrowserRunner
{
    Task<BrowserResult> RunAsync(BrowserRequest request, CancellationToken ct);
}

/// <param name="Executable">The Node executable (from PATH by default).</param>
/// <param name="Arguments">Fixed arguments (the runner script path). NEVER grant material.</param>
/// <param name="Mode">"remote" (S3 hosts only; no local-network permission) or "offline-fixture" (loopback only).</param>
public sealed record BrowserBridgeOptions(string Executable, IReadOnlyList<string> Arguments, string Mode, TimeSpan Timeout)
{
    public static BrowserBridgeOptions Remote(string repositoryRoot) =>
        new("node", [Path.Combine(repositoryRoot, "tests", "DocRelay.Spikes.StorageRemote", "Browser", "browser-runner.mjs")], "remote", TimeSpan.FromMinutes(2));
}

/// <summary>
/// The minimal .NET → Node bridge to the repository's already-approved Playwright (apps/portal). One short-lived
/// runner process per browser request:
/// <list type="bullet">
/// <item>the grant URL, body and headers travel only through the process's standard input (in memory), never in
/// arguments, environment variables or files; the child environment is reduced to PATH, HOME and TMPDIR;</item>
/// <item>remote mode accepts only HTTPS S3 hosts in eu-central-1 (checked here and again in the runner) and never
/// grants local-network access;</item>
/// <item>every request is budgeted (the request plus a conservative GET-class charge for the CORS preflight),
/// passes the atomic dispatch gate, and is cancelled (process tree killed) on stop, cancellation or timeout;</item>
/// <item>stdout must be exactly one JSON result line of known fields; stderr is drained and discarded; failures
/// become sanitized UNEXPECTED_RESPONSE outcomes. Nothing the runner prints reaches evidence verbatim.</item>
/// </list>
/// </summary>
public sealed class NodeBrowserBridge(BrowserBridgeOptions options, RequestBudget? budget, StopController? stop) : IBrowserRunner
{
    public const int MaxOutputBytes = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
    };

    /// <summary>OFFLINE TESTS ONLY: observes the start info (to prove no grant is in arguments or environment).</summary>
    internal Action<ProcessStartInfo>? OnStart { get; set; }

    public async Task<BrowserResult> RunAsync(BrowserRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (options.Mode == "remote" && !TargetValidator.IsAllowedS3RequestUri(request.Grant.Url))
        {
            return Failed(ProviderResponse.NotAttempted);
        }

        if (options.Mode is not ("remote" or "offline-fixture"))
        {
            return Failed(ProviderResponse.NotAttempted);
        }

        if (stop?.IsStopped == true)
        {
            return Failed(ProviderResponse.NotAttempted);
        }

        var reservations = new List<RequestBudget.Reservation>();
        if (budget is not null)
        {
            foreach (var cost in Costs(request))
            {
                var (reservation, _) = budget.TryReserve(cost);
                if (reservation is null)
                {
                    reservations.ForEach(r => r.CancelUndispatched());
                    return Failed(ProviderResponse.NotAttempted);
                }

                reservations.Add(reservation);
            }
        }

        using var ticket = stop?.TryBeginDispatch();
        if (stop is not null && ticket is null)
        {
            reservations.ForEach(r => r.CancelUndispatched());
            return Failed(ProviderResponse.NotAttempted);
        }

        using var linked = stop is null ? CancellationTokenSource.CreateLinkedTokenSource(ct) : CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        linked.CancelAfter(options.Timeout);
        var info = new ProcessStartInfo(options.Executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in options.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment.Clear();
        foreach (var name in new[] { "PATH", "HOME", "TMPDIR", "PLAYWRIGHT_BROWSERS_PATH" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                info.Environment[name] = value;
            }
        }

        OnStart?.Invoke(info);
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("no process");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Not started: nothing was sent.
            reservations.ForEach(r => r.CancelUndispatched());
            return Failed(ProviderResponse.Infrastructure(ResponseKind.UnexpectedResponse));
        }

        using (process)
        {
            try
            {
                var payload = JsonSerializer.Serialize(new RunnerRequest(
                    options.Mode, request.Origin == BrowserOrigin.Allowed ? "allowed" : "disallowed", request.Grant.Url.AbsoluteUri, request.Method,
                    request.Body is null ? null : Convert.ToBase64String(request.Body), request.FileType, request.Headers,
                    request.IncludeCredentials ? "include" : "omit", request.SetAppCookie), Json);
                await process.StandardInput.WriteAsync(payload.AsMemory(), linked.Token);
                process.StandardInput.Close();
                var stdout = ReadBoundedAsync(process.StandardOutput, linked.Token);
                var stderr = ReadBoundedAsync(process.StandardError, linked.Token); // drained, never surfaced
                await process.WaitForExitAsync(linked.Token);
                var output = await stdout;
                await stderr;
                return process.ExitCode == 0 ? Parse(output) : Failed(ProviderResponse.Infrastructure(ResponseKind.UnexpectedResponse));
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                var kind = ct.IsCancellationRequested || stop?.IsStopped == true ? ResponseKind.Cancelled : ResponseKind.Timeout;
                return Failed(ProviderResponse.Infrastructure(kind)); // may have been sent: stays charged
            }
            catch (IOException)
            {
                Kill(process);
                return Failed(ProviderResponse.Infrastructure(ResponseKind.UnexpectedResponse));
            }
        }
    }

    private static IEnumerable<OperationCost> Costs(BrowserRequest request)
    {
        var bytes = request.Body?.LongLength ?? 0;
        yield return new OperationCost(RequestClass.GetClass, 0, 0, 0, 0, 0); // the CORS preflight (conservative)
        yield return request.Method switch
        {
            "PUT" => new OperationCost(RequestClass.PutClass, bytes, 0, 1, bytes, 1),
            "DELETE" => new OperationCost(RequestClass.DeleteClass, 0, 0, 1, 0, 0),
            _ => new OperationCost(RequestClass.GetClass, 0, Budget.BudgetedS3Port.MaxGetBytes, 0, 0, 1),
        };
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[4096];
        var text = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if (text.Length < MaxOutputBytes)
            {
                text.Append(buffer, 0, Math.Min(read, MaxOutputBytes - text.Length));
            }
        }

        return text.ToString();
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static BrowserResult Parse(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != 1)
        {
            return Failed(ProviderResponse.Infrastructure(ResponseKind.UnexpectedResponse));
        }

        RunnerResult? r;
        try
        {
            r = JsonSerializer.Deserialize<RunnerResult>(lines[0], Json);
        }
        catch (JsonException)
        {
            r = null;
        }

        if (r is null)
        {
            return Failed(ProviderResponse.Infrastructure(ResponseKind.UnexpectedResponse));
        }

        static IReadOnlyList<string> Names(IReadOnlyList<string>? names) =>
            (names ?? []).Where(n => n.Length <= 64 && n.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '-')).Distinct().Order(StringComparer.Ordinal).ToList();

        var response = r.FetchSucceeded
            ? r.Status is >= 200 and < 300 ? ProviderResponse.Ok(r.Status.Value) : ProviderResponse.Error(r.Status ?? 0, ErrorCodes.NoErrorBody)
            : r.ErrorName == "TypeError"
                ? new ProviderResponse(ResponseKind.ProviderError, null, ErrorCodes.BrowserBlocked, DenyDetail.None)
                : ProviderResponse.Infrastructure(ResponseKind.UnexpectedResponse);
        return new BrowserResult(response, r.FetchSucceeded, r.SecureContext, Names(r.ExposedHeaderNames), Names(r.SentHeaderNames));
    }

    private static BrowserResult Failed(ProviderResponse response) => new(response, false, false, [], []);

    private sealed record RunnerRequest(
        string Mode, string Origin, string Url, string Method, string? BodyBase64, string? FileType,
        IReadOnlyDictionary<string, string> Headers, string Credentials, bool SetAppCookie);

    private sealed record RunnerResult(
        bool FetchSucceeded, int? Status, string? ErrorName, bool SecureContext,
        IReadOnlyList<string>? ExposedHeaderNames, IReadOnlyList<string>? SentHeaderNames);
}
