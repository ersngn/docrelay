using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Results;
using static DocRelay.Spikes.StorageRemote.Clients.RoleAlias;

namespace DocRelay.Spikes.StorageRemote.Contracts;

/// <summary>
/// Browser cases (matrix §2: RV-10.1–10.3, RV-11.1–11.2, RV-21.1) through <see cref="IBrowserRunner"/>: real
/// Chromium, reserved .invalid test origins, only the document intercepted, real CORS preflight. Storage side effects
/// are verified through the observer. Requires the operator-configured test-bucket CORS rule (allowed origin
/// https://allowed.docrelay-test.invalid; method PUT; AllowedHeaders including Content-Type and
/// x-amz-checksum-sha256; ExposeHeaders x-amz-version-id) captured in the manifest CORS hash (X-03).
/// </summary>
public static partial class Phase1Cases
{
    private static IReadOnlyList<IContractCase> BrowserCases { get; } =
    [
        Case("RV-10.1", [Upl, Sv, Pe, Dl], Rv10_1),
        Case("RV-10.2", [Upl, Obs], Rv10_2),
        Case("RV-10.3", [Upl, Obs, Sv], Rv10_3),
        Case("RV-11.1", [Upl], Rv11_1),
        Case("RV-11.2", [Upl], Rv11_2),
        Case("RV-21.1", [Upl, Obs], Rv21_1),
    ];

    /// <summary>CORS-safelisted response header names (always readable); anything else must be explicitly exposed.</summary>
    private static readonly HashSet<string> SafelistedResponseHeaders = new(StringComparer.Ordinal)
    {
        "cache-control", "content-language", "content-length", "content-type", "expires", "last-modified", "pragma",
    };

    private const string FileType = "application/octet-stream";

    private static IBrowserRunner BrowserOf(CaseContext c) => c.Browser ?? throw new RoleUnavailableException(Upl);

    private static (BrowserRequest Request, string Key, byte[] Body) UploadRequest(CaseContext c, string caseId, BrowserOrigin origin, int seed)
    {
        var body = Payloads.Synthetic(2048, seed);
        var key = c.NewKey(caseId);
        var grant = c.As(Upl).PresignBoundPut(c.Bucket(Stg), key, body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
        return (new BrowserRequest(origin, grant, "PUT", body, FileType, new Dictionary<string, string> { ["x-amz-checksum-sha256"] = Payloads.Sha256Base64(body) }), key, body);
    }

    private static bool OnlyVersionIdExposed(BrowserResult r) =>
        r.ExposedHeaderNames.Contains("x-amz-version-id") && r.ExposedHeaderNames.All(n => n == "x-amz-version-id" || SafelistedResponseHeaders.Contains(n));

    /// <summary>A browser-level refusal counts only with a passed positive control, a genuine browser block (not an
    /// infrastructure outcome) and the expected storage state.</summary>
    private static CaseOutcome BrowserNegative(CaseOutcome control, BrowserResult result, bool storageUnchanged, string what)
    {
        if (control.Status != CaseStatus.Passed)
        {
            return new CaseOutcome(CaseStatus.Inconclusive, $"{what}: positive control did not pass");
        }

        if (result.Response.Kind is ResponseKind.NotAttempted || RemoteErrorClassifier.IsInfrastructure(result.Response))
        {
            return new CaseOutcome(CaseStatus.Inconclusive, $"{what}: not observed ({result.Response.Kind})");
        }

        if (result.FetchSucceeded)
        {
            return new CaseOutcome(CaseStatus.Failed, $"{what}: the browser request was not blocked", result.Response.HttpStatus);
        }

        return !storageUnchanged
            ? new CaseOutcome(CaseStatus.Failed, $"{what}: a storage side effect occurred")
            : result.BlockedByBrowser
                ? new CaseOutcome(CaseStatus.Passed, $"{what}: blocked by the browser; storage unchanged", null, ErrorCodes.BrowserBlocked)
                : new CaseOutcome(CaseStatus.Inconclusive, $"{what}: refused without a browser block ({result.Response.ErrorCode})");
    }

    // RV-10.1: a bucket without CORS (clean) refuses cross-origin reads. Positive control: the same grant from a
    // non-browser client succeeds. A non-safelisted request header forces a real preflight.
    private static async Task<CaseOutcome> Rv10_1(CaseContext c, CancellationToken ct)
    {
        var browser = BrowserOf(c);
        var (seed, version, key) = await SeedCleanAsync(c, "RV-10.1", ct);
        if (version is null)
        {
            return seed;
        }

        var dl = c.As(Dl);
        var get = new GrantRequest(GrantMutation.None, null, null, null, BodyMode.ContentLength, null);
        var control = CaseEvaluator.EvaluatePositive((await dl.SendGrantAsync(dl.PresignVersionGet(c.Bucket(Cln), key, version, TimeSpan.FromMinutes(5), null, null), get, ct)).Response, true);
        var grant = dl.PresignVersionGet(c.Bucket(Cln), key, version, TimeSpan.FromMinutes(5), null, null);
        var result = await browser.RunAsync(new BrowserRequest(BrowserOrigin.Allowed, grant, "GET", null, null, new Dictionary<string, string> { ["x-docrelay-probe"] = "1" }), ct);
        return CaseEvaluator.Combine([control, BrowserNegative(control, result, true, "cross-origin read from the clean bucket")]);
    }

    // RV-10.2: the allowed origin's PUT with a real File body succeeds; exactly one version is stored; of the
    // non-safelisted response headers only x-amz-version-id is exposed.
    private static async Task<CaseOutcome> Rv10_2(CaseContext c, CancellationToken ct)
    {
        var (request, key, _) = UploadRequest(c, "RV-10.2", BrowserOrigin.Allowed, 1021);
        var result = await BrowserOf(c).RunAsync(request, ct);
        var count = await c.CountVersionsAsync(Stg, key, ct);
        return count is null
            ? CaseEvaluator.SideEffectUnavailable("version count")
            : CaseEvaluator.EvaluatePositive(result.Response, result.SecureContext && count == 1 && OnlyVersionIdExposed(result)) with
            {
                Reason = $"allowed-origin upload; versions={count}; exposed={string.Join(',', result.ExposedHeaderNames)}",
            };
    }

    // RV-10.3: a disallowed origin, an unlisted request header and a DELETE never reach storage (preflight blocks):
    // 0 new versions; the pinned object stays intact. Positive control: the allowed-origin upload (RV-10.2 shape).
    private static async Task<CaseOutcome> Rv10_3(CaseContext c, CancellationToken ct)
    {
        var browser = BrowserOf(c);
        var (allowedRequest, allowedKey, _) = UploadRequest(c, "RV-10.3-control", BrowserOrigin.Allowed, 1031);
        var allowed = await browser.RunAsync(allowedRequest, ct);
        var control = CaseEvaluator.EvaluatePositive(allowed.Response, await c.CountVersionsAsync(Stg, allowedKey, ct) == 1);
        var parts = new List<CaseOutcome> { control };

        var (disallowed, disallowedKey, _) = UploadRequest(c, "RV-10.3-origin", BrowserOrigin.Disallowed, 1032);
        parts.Add(BrowserNegative(control, await browser.RunAsync(disallowed, ct), await c.CountVersionsAsync(Stg, disallowedKey, ct) == 0, "disallowed origin"));

        var (unlisted, unlistedKey, _) = UploadRequest(c, "RV-10.3-header", BrowserOrigin.Allowed, 1033);
        unlisted = unlisted with { Headers = new Dictionary<string, string>(unlisted.Headers) { ["x-docrelay-unlisted"] = "1" } };
        parts.Add(BrowserNegative(control, await browser.RunAsync(unlisted, ct), await c.CountVersionsAsync(Stg, unlistedKey, ct) == 0, "unlisted request header"));

        var pinnedBody = Payloads.Synthetic(256, 1034);
        var pinnedKey = c.NewKey("RV-10.3-pinned");
        var (pinnedSeed, pinnedVersion) = await c.SeedAsync(Upl, Stg, pinnedKey, pinnedBody, ct);
        if (pinnedVersion is null)
        {
            parts.Add(pinnedSeed);
            return CaseEvaluator.Combine(parts);
        }

        var deleteGrant = c.As(Upl).PresignBoundPut(c.Bucket(Stg), pinnedKey, 0, Payloads.Sha256Base64([]), TimeSpan.FromMinutes(5));
        var deletion = await browser.RunAsync(new BrowserRequest(BrowserOrigin.Allowed, deleteGrant, "DELETE", null, null, new Dictionary<string, string>()), ct);
        var pinned = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), pinnedKey, pinnedVersion, ct);
        var intact = await c.CountVersionsAsync(Stg, pinnedKey, ct) == 1 && pinned.Body?.AsSpan().SequenceEqual(pinnedBody) == true;
        parts.Add(BrowserNegative(control, deletion, intact, "cross-origin DELETE"));
        return CaseEvaluator.Combine(parts);
    }

    // RV-11.1: credentials 'omit' uploads carry no cookies (request header NAMES observed in the browser; the
    // capture is proven by seeing the request's own checksum header).
    private static async Task<CaseOutcome> Rv11_1(CaseContext c, CancellationToken ct)
    {
        var (request, _, _) = UploadRequest(c, "RV-11.1", BrowserOrigin.Allowed, 1111);
        var result = await BrowserOf(c).RunAsync(request with { SetAppCookie = true }, ct);
        var captured = result.SentHeaderNames.Contains("x-amz-checksum-sha256");
        return !captured
            ? new CaseOutcome(CaseStatus.Inconclusive, "request header names were not captured")
            : CaseEvaluator.EvaluatePositive(result.Response, !result.SentHeaderNames.Contains("cookie")) with { Reason = "credentials 'omit': no Cookie header sent" };
    }

    // RV-11.2: application cookies (present on the app origin) never reach the storage host, even with
    // credentials 'include'. Whether the credentialed request is allowed (ACAC) is recorded, not judged.
    private static async Task<CaseOutcome> Rv11_2(CaseContext c, CancellationToken ct)
    {
        var (request, _, _) = UploadRequest(c, "RV-11.2", BrowserOrigin.Allowed, 1121);
        var result = await BrowserOf(c).RunAsync(request with { IncludeCredentials = true, SetAppCookie = true }, ct);
        if (RemoteErrorClassifier.IsInfrastructure(result.Response) || result.Response.Kind == ResponseKind.NotAttempted)
        {
            return new CaseOutcome(CaseStatus.Inconclusive, $"not observed ({result.Response.Kind})");
        }

        if (!result.SentHeaderNames.Contains("x-amz-checksum-sha256"))
        {
            return new CaseOutcome(CaseStatus.Inconclusive, "request header names were not captured");
        }

        return result.SentHeaderNames.Contains("cookie")
            ? new CaseOutcome(CaseStatus.Failed, "an application cookie was sent to the storage host")
            : new CaseOutcome(CaseStatus.Passed, $"no application cookie reached storage; credentialed request {(result.FetchSucceeded ? "allowed (ACAC present)" : "blocked by the browser (no ACAC)")}");
    }

    // RV-21.1: preflight with the checksum header from a real File body: the allowed origin succeeds with only
    // x-amz-version-id exposed; another origin is blocked and stores nothing.
    private static async Task<CaseOutcome> Rv21_1(CaseContext c, CancellationToken ct)
    {
        var browser = BrowserOf(c);
        var (allowedRequest, allowedKey, _) = UploadRequest(c, "RV-21.1", BrowserOrigin.Allowed, 2111);
        var allowed = await browser.RunAsync(allowedRequest, ct);
        var control = CaseEvaluator.EvaluatePositive(allowed.Response, await c.CountVersionsAsync(Stg, allowedKey, ct) == 1 && OnlyVersionIdExposed(allowed));
        var (other, otherKey, _) = UploadRequest(c, "RV-21.1-other", BrowserOrigin.Disallowed, 2112);
        return CaseEvaluator.Combine([control, BrowserNegative(control, await browser.RunAsync(other, ct), await c.CountVersionsAsync(Stg, otherKey, ct) == 0, "other origin")]);
    }
}
