using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Results;
using static DocRelay.Spikes.StorageRemote.Clients.RoleAlias;

namespace DocRelay.Spikes.StorageRemote.Contracts;

/// <summary>A Phase 1 Category A contract case. Implementations exist only as code; NOTHING here has run
/// against AWS. Expected codes are hypotheses from AWS documentation or SeaweedFS behaviour.</summary>
public interface IContractCase
{
    string Id { get; }

    IReadOnlyList<RoleAlias> Identities { get; }

    Task<CaseOutcome> RunAsync(CaseContext context, CancellationToken ct);
}

public sealed record DelegateCase(string Id, IReadOnlyList<RoleAlias> Identities, Func<CaseContext, CancellationToken, Task<CaseOutcome>> Body) : IContractCase
{
    public Task<CaseOutcome> RunAsync(CaseContext context, CancellationToken ct) => Body(context, ct);
}

/// <summary>Exact-version storage, replay, upload-size and SHA-256 cases (matrix §2: RV-01..RV-06, RV-09, RV-20).</summary>
public static partial class Phase1Cases
{
    private const string Stg = "STG";
    private const string Cln = "CLN";
    private const string Exp = "EXP";

    internal static readonly (int, string) AccessDenied = (403, ErrorCodes.AccessDenied);
    internal static readonly (int, string) SignatureMismatch = (403, ErrorCodes.SignatureDoesNotMatch);
    internal static readonly (int, string)[] HeadDenied = [(403, ErrorCodes.NoErrorBody), (403, ErrorCodes.Forbidden)];

    /// <summary>Every implemented case. Built lazily so that the per-file case lists are initialized first.</summary>
    public static IReadOnlyList<IContractCase> All => AllCases.Value;

    private static readonly Lazy<IReadOnlyList<IContractCase>> AllCases = new(() =>
    [
        Case("RV-01", [Sv, Upl, Obs], Rv01),
        Case("RV-02.1", [Upl, Sv], Rv02_1),
        Case("RV-02.2", [Upl, Sv, Del, Obs], Rv02_2),
        Case("RV-02.3", [Upl, Sv, Dl], Rv02_3),
        Case("RV-03.1", [Upl, Sv, Obs], Rv03_1),
        Case("RV-04.1", [Upl, Sv], Rv04_1),
        Case("RV-04.2", [Upl, Obs], Rv04_2),
        Case("RV-04.3", [Upl], Rv04_3),
        Case("RV-04.4", [Upl, Obs], Rv04_4),
        Case("RV-04.5", [Upl, Obs], Rv04_5),
        Case("RV-04.6", [Upl, Obs], Rv04_6),
        Case("RV-04.7", [Upl, Obs], Rv04_7),
        Case("RV-05.1", [Upl, Sv], Rv05_1),
        Case("RV-05.2", [Upl, Obs], Rv05_2),
        Case("RV-05.3", [Upl, Obs], Rv05_3),
        Case("RV-05.4", [Upl, Sv], Rv05_4),
        Case("RV-06.1", [Upl], Rv06_1),
        Case("RV-09.1", [Upl, Sv], Rv09_1),
        Case("RV-20.1", [Upl, Sv], Rv20_1),
        .. IdentityCases,
        .. GrantCases,
        .. PromotionCases,
        .. ControlCases,
        .. BrowserCases,
    ]);

    private static DelegateCase Case(string id, RoleAlias[] identities, Func<CaseContext, CancellationToken, Task<CaseOutcome>> body) =>
        new(id, identities, body);

    internal static DenialExpectation Deny(string hypothesis, params (int Status, string Code)[] accepted) =>
        new(accepted.Select(a => new AcceptedDenial(a.Status, a.Code)).ToList(), null, hypothesis);

    internal static DenialExpectation DenyAttributed(string hypothesis, DenyDetail[] details, params (int Status, string Code)[] accepted) =>
        new(accepted.Select(a => new AcceptedDenial(a.Status, a.Code)).ToList(), details.ToHashSet(), hypothesis);

    internal static async Task<CaseOutcome> NegativeWithUnchangedCount(
        CaseContext c, CaseOutcome control, string bucket, string key, Func<Task<ProviderResponse>> attempt, DenialExpectation expectation, CancellationToken ct)
    {
        var before = await c.CountVersionsAsync(bucket, key, ct);
        var response = await attempt();
        var after = await c.CountVersionsAsync(bucket, key, ct);
        var outcome = CaseEvaluator.EvaluateNegative(control, response, expectation, before is null || after is null || after == before);
        // An unavailable count is never treated as an unexpected side effect (FAILED) nor as a confirmed one (PASSED).
        return (before is null || after is null) && outcome.Status == CaseStatus.Passed
            ? CaseEvaluator.SideEffectUnavailable("version count") with { HttpStatus = outcome.HttpStatus, ErrorCode = outcome.ErrorCode, Detail = outcome.Detail }
            : outcome;
    }

    // RV-01: buckets are private. Positive control: sv GET by version. Negatives: anonymous GET, PUT, LIST.
    private static async Task<CaseOutcome> Rv01(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-01");
        var body = Payloads.Synthetic(64, 101);
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, body, ct);
        if (version is null)
        {
            return seed;
        }

        var read = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, version, ct);
        var control = CaseEvaluator.EvaluatePositive(read.Response, read.Body?.AsSpan().SequenceEqual(body) == true);
        var expectation = Deny("anonymous requests are refused with AccessDenied (S3 docs; BPA on)", AccessDenied);
        var anonymous = c.As(Sv);

        // E-cfg: account-level (S3 Control) and bucket-level Block Public Access, all four settings on.
        var account = c.AccountPrivacy is null
            ? CaseOutcome.Blocked("account-level BPA reader unavailable")
            : await c.AccountPrivacy.ReadAccountPublicAccessBlockAsync(ct) is var (accountResponse, allFour)
                ? CaseEvaluator.EvaluatePositive(accountResponse, allFour == true) with { Reason = "account-level Block Public Access: all four settings on" }
                : CaseOutcome.Blocked("unreachable");
        var bucketBpa = new List<CaseOutcome>();
        foreach (var bucket in c.Manifest.Buckets)
        {
            var bpa = await c.As(Obs).GetBucketConfigAsync(bucket.Name, BucketConfigKind.PublicAccessBlock, ct);
            bucketBpa.Add(CaseEvaluator.EvaluatePositive(bpa.Response, AllFourOn(bpa.CanonicalJson)) with { Reason = $"{bucket.LogicalName} bucket-level Block Public Access: all four settings on" });
        }

        // The public-policy negative is an operator step (setup admin, before any object): gate-validated,
        // human-reviewed OPERATOR_OBSERVED evidence, recorded separately by the coordinator.
        var operatorPart = Execution.OperatorEvidenceValidator.Summarize("RV-01", c.OperatorEvidence, c.Manifest);

        return CaseEvaluator.Combine(
        [
            control,
            account,
            .. bucketBpa,
            operatorPart,
            CaseEvaluator.EvaluateNegative(control, await anonymous.AnonymousAsync(HttpMethod.Get, c.Bucket(Stg), key, ct), expectation, true),
            await NegativeWithUnchangedCount(c, control, Stg, key, () => anonymous.AnonymousAsync(HttpMethod.Put, c.Bucket(Stg), key, ct), expectation, ct),
            CaseEvaluator.EvaluateNegative(control, await anonymous.AnonymousAsync(HttpMethod.Get, c.Bucket(Stg), null, ct), expectation, true),
            CaseEvaluator.EvaluateNegative(control, await anonymous.AnonymousAsync(HttpMethod.Head, c.Bucket(Stg), key, ct), Deny("anonymous HEAD is refused (no error body)", HeadDenied), true),
        ]);
    }

    private static bool AllFourOn(string? canonicalJson)
    {
        if (canonicalJson is null)
        {
            return false;
        }

        using var doc = System.Text.Json.JsonDocument.Parse(canonicalJson);
        return new[] { "blockPublicAcls", "ignorePublicAcls", "blockPublicPolicy", "restrictPublicBuckets" }
            .All(p => doc.RootElement.TryGetProperty(p, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True);
    }

    // RV-02.1: two writes give two concrete version ids; each GET by version returns its own bytes.
    private static async Task<CaseOutcome> Rv02_1(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-02.1");
        var first = Payloads.Synthetic(128, 201);
        var second = Payloads.Synthetic(128, 202);
        var (o1, v1) = await c.SeedAsync(Upl, Stg, key, first, ct);
        var (o2, v2) = await c.SeedAsync(Upl, Stg, key, second, ct);
        if (v1 is null || v2 is null)
        {
            return CaseEvaluator.Combine([o1, o2]);
        }

        var r1 = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, v1, ct);
        var r2 = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, v2, ct);
        return CaseEvaluator.Combine(
        [
            CaseEvaluator.EvaluatePositive(r1.Response, v1 != v2 && r1.Body?.AsSpan().SequenceEqual(first) == true),
            CaseEvaluator.EvaluatePositive(r2.Response, r2.Body?.AsSpan().SequenceEqual(second) == true),
        ]);
    }

    // RV-02.2: unknown, malformed, deleted and other-key version ids never return data.
    private static async Task<CaseOutcome> Rv02_2(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-02.2");
        var other = c.NewKey("RV-02.2-other");
        var (o1, v1) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 221), ct);
        var (o2, v2) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 222), ct);
        var (o3, vOther) = await c.SeedAsync(Upl, Stg, other, Payloads.Synthetic(64, 223), ct);
        if (v1 is null || v2 is null || vOther is null)
        {
            return CaseEvaluator.Combine([o1, o2, o3]);
        }

        var control = CaseEvaluator.EvaluatePositive((await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, v2, ct)).Response, true);
        var deleted = await c.As(Del).DeleteVersionAsync(c.Bucket(Stg), key, v1, ct);
        var expectation = Deny("S3 refuses unknown/deleted ids with 404 NoSuchVersion and malformed ids with 400 InvalidArgument (UNKNOWN on AWS until observed)",
            (404, ErrorCodes.NoSuchVersion), (400, ErrorCodes.InvalidArgument));
        async Task<CaseOutcome> Try(string versionId) =>
            CaseEvaluator.EvaluateNegative(control, (await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, versionId, ct)).Response, expectation, true);
        return CaseEvaluator.Combine(
        [
            control,
            CaseEvaluator.EvaluatePositive(deleted, true),
            await Try("3HL4kqtJlcpXroDTDmJ.rmSpXd3dIbrHY"),
            await Try("not a version id"),
            await Try(v1),
            await Try(vOther),
        ]);
    }

    // RV-02.3: a bad version id never falls back to the latest bytes (sv and dl).
    private static async Task<CaseOutcome> Rv02_3(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-02.3");
        var latest = Payloads.Synthetic(64, 232);
        var (o1, v1) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 231), ct);
        var (o2, v2) = await c.SeedAsync(Upl, Stg, key, latest, ct);
        if (v1 is null || v2 is null)
        {
            return CaseEvaluator.Combine([o1, o2]);
        }

        var control = CaseEvaluator.EvaluatePositive((await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, v1, ct)).Response, true);
        var bad = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, "bad-version-id", ct);
        var servedLatest = bad.Body is not null && bad.Body.AsSpan().SequenceEqual(latest);
        var expectation = Deny("bad ids are refused; the latest version is never served instead", (404, ErrorCodes.NoSuchVersion), (400, ErrorCodes.InvalidArgument));
        return CaseEvaluator.Combine([control, CaseEvaluator.EvaluateNegative(control, bad.Response, expectation, !servedLatest)]);
    }

    // RV-03.1 (native part only): a replayed grant and an overwrite add versions; the first version is unchanged.
    // Application-level pinning and one-time finalize are NOT verified here (RV-03.2, Phase 3A).
    private static async Task<CaseOutcome> Rv03_1(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-03.1");
        var body = Payloads.Synthetic(256, 301);
        var upl = c.As(Upl);
        var grant = upl.PresignBoundPut(c.Bucket(Stg), key, body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
        var headers = new Dictionary<string, string> { ["x-amz-checksum-sha256"] = Payloads.Sha256Base64(body) };
        var first = await upl.SendGrantAsync(grant, new GrantRequest(GrantMutation.None, null, null, body, BodyMode.ContentLength, headers), ct);
        var pinned = first.VersionIdHeader;
        if (CaseEvaluator.EvaluatePositive(first.Response, Payloads.IsConcreteVersion(pinned)) is { Status: not CaseStatus.Passed } failed)
        {
            return failed;
        }

        var replay = await upl.SendGrantAsync(grant, new GrantRequest(GrantMutation.None, null, null, body, BodyMode.ContentLength, headers), ct);
        var overwrite = await upl.PutAsync(new PutRequest(c.Bucket(Stg), key, Payloads.Synthetic(256, 302)), ct);
        var read = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, pinned!, ct);
        var count = await c.CountVersionsAsync(Stg, key, ct);
        if (count is null)
        {
            return CaseEvaluator.SideEffectUnavailable("version count");
        }

        return CaseEvaluator.Combine(
        [
            CaseEvaluator.EvaluatePositive(replay.Response, replay.VersionIdHeader != pinned),
            CaseEvaluator.EvaluatePositive(overwrite.Response, overwrite.VersionId != pinned),
            CaseEvaluator.EvaluatePositive(read.Response, read.Body?.AsSpan().SequenceEqual(body) == true && count == 3),
        ]);
    }

    private static async Task<GrantResponse> BoundPut(CaseContext c, string key, long signedLength, byte[] body, string checksum, BodyMode mode, CancellationToken ct)
    {
        var upl = c.As(Upl);
        var grant = upl.PresignBoundPut(c.Bucket(Stg), key, signedLength, checksum, TimeSpan.FromMinutes(5));
        var headers = new Dictionary<string, string> { ["x-amz-checksum-sha256"] = checksum };
        return await upl.SendGrantAsync(grant, new GrantRequest(GrantMutation.None, null, null, body, mode, headers), ct);
    }

    // RV-04.1: exactly 25,000,000 bytes are accepted by a bound PUT and read back intact.
    private static async Task<CaseOutcome> Rv04_1(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-04.1");
        var body = Payloads.Synthetic(HarnessConstants.ApplicationUploadLimitBytes, 401);
        var put = await BoundPut(c, key, body.LongLength, body, Payloads.Sha256Base64(body), BodyMode.ContentLength, ct);
        if (!Payloads.IsConcreteVersion(put.VersionIdHeader))
        {
            return CaseEvaluator.EvaluatePositive(put.Response, false);
        }

        var head = await c.As(Sv).HeadAsync(c.Bucket(Stg), key, put.VersionIdHeader, checksumMode: true, ct);
        return CaseEvaluator.EvaluatePositive(put.Response,
            head.ContentLength == HarnessConstants.ApplicationUploadLimitBytes && head.ChecksumSha256Base64 == Payloads.Sha256Base64(body));
    }

    // RV-04.3: positive control for RV-04.2 — signed length 25,000,001 with the same body is accepted.
    private static async Task<CaseOutcome> Rv04_3(CaseContext c, CancellationToken ct)
    {
        var body = Payloads.Synthetic(HarnessConstants.BoundaryOversizeBytes, 402);
        var put = await BoundPut(c, c.NewKey("RV-04.3"), body.LongLength, body, Payloads.Sha256Base64(body), BodyMode.ContentLength, ct);
        return CaseEvaluator.EvaluatePositive(put.Response, Payloads.IsConcreteVersion(put.VersionIdHeader));
    }

    // RV-04.2: a 25,000,001-byte body with ITS OWN checksum is refused when the signed length is 25,000,000.
    // The checksum matches the body actually sent, so only the signed length can cause the refusal.
    private static async Task<CaseOutcome> Rv04_2(CaseContext c, CancellationToken ct)
    {
        var control = await Rv04_3(c, ct);
        var key = c.NewKey("RV-04.2");
        var body = Payloads.Synthetic(HarnessConstants.BoundaryOversizeBytes, 402);
        return await NegativeWithUnchangedCount(c, control, Stg, key,
            async () => (await BoundPut(c, key, HarnessConstants.ApplicationUploadLimitBytes, body, Payloads.Sha256Base64(body), BodyMode.ContentLength, ct)).Response,
            Deny("a body longer than the signed Content-Length fails SigV4 (SeaweedFS: SignatureDoesNotMatch; AWS UNKNOWN)", SignatureMismatch), ct);
    }

    // RV-04.4: a genuine 25,000,000-byte declaration (its checksum) with 25,000,001 bytes sent is refused.
    private static async Task<CaseOutcome> Rv04_4(CaseContext c, CancellationToken ct)
    {
        var control = await Rv04_1(c, ct);
        var key = c.NewKey("RV-04.4");
        var declared = Payloads.Synthetic(HarnessConstants.ApplicationUploadLimitBytes, 404);
        var sent = Payloads.Synthetic(HarnessConstants.BoundaryOversizeBytes, 404);
        return await NegativeWithUnchangedCount(c, control, Stg, key,
            async () => (await BoundPut(c, key, declared.LongLength, sent, Payloads.Sha256Base64(declared), BodyMode.ContentLength, ct)).Response,
            Deny("signed length mismatch (and checksum mismatch) is refused", SignatureMismatch, (400, ErrorCodes.BadDigest)), ct);
    }

    // RV-04.5: N−1 and N+1 bytes against a signed length N, with the declared checksum header unchanged.
    private static async Task<CaseOutcome> Rv04_5(CaseContext c, CancellationToken ct)
    {
        const int n = 4096;
        var declared = Payloads.Synthetic(n, 405);
        var control = CaseEvaluator.EvaluatePositive(
            (await BoundPut(c, c.NewKey("RV-04.5-control"), n, declared, Payloads.Sha256Base64(declared), BodyMode.ContentLength, ct)).Response, true);
        var parts = new List<CaseOutcome> { control };
        foreach (var length in new[] { n - 1, n + 1 })
        {
            var key = c.NewKey("RV-04.5");
            var sent = Payloads.Synthetic(length, 405);
            parts.Add(await NegativeWithUnchangedCount(c, control, Stg, key,
                async () => (await BoundPut(c, key, n, sent, Payloads.Sha256Base64(declared), BodyMode.ContentLength, ct)).Response,
                Deny("Content-Length differs from the signed value", SignatureMismatch), ct));
        }

        return CaseEvaluator.Combine(parts);
    }

    // RV-04.6: empty body and chunked transfer (no Content-Length) against a bound grant.
    private static async Task<CaseOutcome> Rv04_6(CaseContext c, CancellationToken ct)
    {
        const int n = 2048;
        var body = Payloads.Synthetic(n, 406);
        var control = CaseEvaluator.EvaluatePositive(
            (await BoundPut(c, c.NewKey("RV-04.6-control"), n, body, Payloads.Sha256Base64(body), BodyMode.ContentLength, ct)).Response, true);
        var emptyKey = c.NewKey("RV-04.6-empty");
        var chunkedKey = c.NewKey("RV-04.6-chunked");
        var expectation = Deny("empty or chunked bodies are refused (SigV4 mismatch, or S3 refuses chunked without a length: 411/501)",
            SignatureMismatch, (411, ErrorCodes.MissingContentLength), (501, ErrorCodes.NotImplemented));
        return CaseEvaluator.Combine(
        [
            control,
            await NegativeWithUnchangedCount(c, control, Stg, emptyKey,
                async () => (await BoundPut(c, emptyKey, n, [], Payloads.Sha256Base64(body), BodyMode.ContentLength, ct)).Response, expectation, ct),
            await NegativeWithUnchangedCount(c, control, Stg, chunkedKey,
                async () => (await BoundPut(c, chunkedKey, n, body, Payloads.Sha256Base64(body), BodyMode.Chunked, ct)).Response, expectation, ct),
        ]);
    }

    // RV-04.7: a PUT grant cannot start a multipart upload (POST ?uploads with the same signature).
    private static async Task<CaseOutcome> Rv04_7(CaseContext c, CancellationToken ct)
    {
        const int n = 1024;
        var body = Payloads.Synthetic(n, 407);
        var control = CaseEvaluator.EvaluatePositive(
            (await BoundPut(c, c.NewKey("RV-04.7-control"), n, body, Payloads.Sha256Base64(body), BodyMode.ContentLength, ct)).Response, true);
        var key = c.NewKey("RV-04.7");
        var upl = c.As(Upl);
        var expectation = Deny("a POST ?uploads (CreateMultipartUpload) with a PUT grant fails SigV4", SignatureMismatch);
        var parts = new List<CaseOutcome> { control };
        foreach (var mutation in new[] { GrantMutation.AddUploadsSubresource, GrantMutation.None })
        {
            var grant = upl.PresignBoundPut(c.Bucket(Stg), key, n, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
            var uploadsBefore = await c.As(Obs).CountMultipartUploadsAsync(c.Bucket(Stg), key, ct);
            var outcome = await NegativeWithUnchangedCount(c, control, Stg, key,
                async () => (await upl.SendGrantAsync(grant, new GrantRequest(mutation, null, HttpMethod.Post, [], BodyMode.ContentLength, null), ct)).Response,
                expectation, ct);
            var uploadsAfter = await c.As(Obs).CountMultipartUploadsAsync(c.Bucket(Stg), key, ct);
            parts.Add(outcome.Status != CaseStatus.Passed ? outcome
                : uploadsBefore.Count is null || uploadsAfter.Count is null ? CaseEvaluator.SideEffectUnavailable("multipart upload count")
                : uploadsAfter.Count != uploadsBefore.Count ? new CaseOutcome(CaseStatus.Failed, "a multipart upload was started with a PUT grant")
                : outcome);
        }

        return CaseEvaluator.Combine(parts);
    }

    // RV-05.1: the signed checksum is stored for the exact version.
    private static async Task<CaseOutcome> Rv05_1(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-05.1");
        var body = Payloads.Synthetic(8192, 501);
        var put = await BoundPut(c, key, body.LongLength, body, Payloads.Sha256Base64(body), BodyMode.ContentLength, ct);
        if (!Payloads.IsConcreteVersion(put.VersionIdHeader))
        {
            return CaseEvaluator.EvaluatePositive(put.Response, false);
        }

        var head = await c.As(Sv).HeadAsync(c.Bucket(Stg), key, put.VersionIdHeader, checksumMode: true, ct);
        return CaseEvaluator.Combine(
        [
            CaseEvaluator.EvaluatePositive(put.Response, true),
            CaseEvaluator.EvaluatePositive(head.Response, head.ChecksumSha256Base64 == Payloads.Sha256Base64(body)),
        ]);
    }

    // RV-05.2: same length, other bytes, declared checksum → BadDigest; nothing stored.
    private static async Task<CaseOutcome> Rv05_2(CaseContext c, CancellationToken ct)
    {
        var control = await Rv05_1(c, ct);
        var key = c.NewKey("RV-05.2");
        var declared = Payloads.Synthetic(8192, 502);
        var other = Payloads.Synthetic(8192, 503);
        return await NegativeWithUnchangedCount(c, control, Stg, key,
            async () => (await BoundPut(c, key, declared.LongLength, other, Payloads.Sha256Base64(declared), BodyMode.ContentLength, ct)).Response,
            Deny("S3 documents 400 BadDigest for a checksum mismatch", (400, ErrorCodes.BadDigest)), ct);
    }

    // RV-05.3: replaced or missing signed checksum header → refused.
    private static async Task<CaseOutcome> Rv05_3(CaseContext c, CancellationToken ct)
    {
        var control = await Rv05_1(c, ct);
        var declared = Payloads.Synthetic(4096, 504);
        var other = Payloads.Synthetic(4096, 505);
        var upl = c.As(Upl);
        var parts = new List<CaseOutcome>();
        foreach (var replace in new[] { true, false })
        {
            var key = c.NewKey("RV-05.3");
            var grant = upl.PresignBoundPut(c.Bucket(Stg), key, declared.LongLength, Payloads.Sha256Base64(declared), TimeSpan.FromMinutes(5));
            var headers = replace ? new Dictionary<string, string> { ["x-amz-checksum-sha256"] = Payloads.Sha256Base64(other) } : null;
            parts.Add(await NegativeWithUnchangedCount(c, control, Stg, key,
                async () => (await upl.SendGrantAsync(grant, new GrantRequest(GrantMutation.None, null, null, other, BodyMode.ContentLength, headers), ct)).Response,
                Deny("a signed header that is replaced or missing fails SigV4", SignatureMismatch), ct));
        }

        return CaseEvaluator.Combine(parts);
    }

    // RV-05.4: exact-version checksum metadata; ETag is not the SHA-256.
    private static async Task<CaseOutcome> Rv05_4(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-05.4");
        var a = Payloads.Synthetic(1024, 541);
        var b = Payloads.Synthetic(1024, 542);
        var (oa, va) = await c.SeedAsync(Upl, Stg, key, a, ct);
        var (ob, vb) = await c.SeedAsync(Upl, Stg, key, b, ct);
        if (va is null || vb is null)
        {
            return CaseEvaluator.Combine([oa, ob]);
        }

        var ha = await c.As(Sv).HeadAsync(c.Bucket(Stg), key, va, checksumMode: true, ct);
        var hb = await c.As(Sv).HeadAsync(c.Bucket(Stg), key, vb, checksumMode: true, ct);
        var etagIsNotSha = ha.ETag is null || !ha.ETag.Trim('"').Equals(Payloads.Sha256Hex(a), StringComparison.OrdinalIgnoreCase);
        return CaseEvaluator.Combine(
        [
            CaseEvaluator.EvaluatePositive(ha.Response, ha.ChecksumSha256Base64 == Payloads.Sha256Base64(a) && etagIsNotSha),
            CaseEvaluator.EvaluatePositive(hb.Response, hb.ChecksumSha256Base64 == Payloads.Sha256Base64(b)),
        ]);
    }

    // RV-06.1: the presigner's signed header set is exactly content-length;host;x-amz-checksum-sha256, and works.
    private static async Task<CaseOutcome> Rv06_1(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-06.1");
        var body = Payloads.Synthetic(512, 601);
        var upl = c.As(Upl);
        var grant = upl.PresignBoundPut(c.Bucket(Stg), key, body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
        var names = GrantTamper.SignedHeaderNames(grant.Url).Order(StringComparer.Ordinal).ToList();
        var expected = new[] { "content-length", "host", "x-amz-checksum-sha256" };
        var put = await upl.SendGrantAsync(grant, new GrantRequest(GrantMutation.None, null, null, body, BodyMode.ContentLength,
            new Dictionary<string, string> { ["x-amz-checksum-sha256"] = Payloads.Sha256Base64(body) }), ct);
        var control = CaseEvaluator.EvaluatePositive(put.Response, names.SequenceEqual(expected, StringComparer.Ordinal));

        // Negative variant (inspection only, no request): the same grant presigned with WHEN_SUPPORTED. Any header
        // beyond the WHEN_REQUIRED set is recorded by NAME; the harness itself always presigns with WHEN_REQUIRED.
        var supported = upl.SignedHeaderNamesWhenSupported(c.Bucket(Stg), c.NewKey("RV-06.1-supported"), body.LongLength, Payloads.Sha256Base64(body))
            .Order(StringComparer.Ordinal).ToList();
        var added = supported.Except(expected, StringComparer.Ordinal).ToList();
        return control with
        {
            Reason = $"{control.Reason}; WHEN_REQUIRED signed headers: {string.Join(';', names)}; WHEN_SUPPORTED adds: "
                + (added.Count == 0 ? "none" : string.Join(';', added)),
        };
    }

    // RV-09.1: s3:GetObjectVersion allows both HEAD and GET by version (R20 on S3).
    private static async Task<CaseOutcome> Rv09_1(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-09.1");
        var body = Payloads.Synthetic(256, 901);
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, body, ct);
        if (version is null)
        {
            return seed;
        }

        var head = await c.As(Sv).HeadAsync(c.Bucket(Stg), key, version, checksumMode: false, ct);
        var get = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, version, ct);
        return CaseEvaluator.Combine(
        [
            CaseEvaluator.EvaluatePositive(head.Response, head.ContentLength == body.LongLength),
            CaseEvaluator.EvaluatePositive(get.Response, get.Body?.AsSpan().SequenceEqual(body) == true),
        ]);
    }

    // RV-20.1: HEAD by version returns size and SHA-256 with no list permission.
    private static async Task<CaseOutcome> Rv20_1(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-20.1");
        var body = Payloads.Synthetic(777, 2001);
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, body, ct);
        if (version is null)
        {
            return seed;
        }

        var head = await c.As(Sv).HeadAsync(c.Bucket(Stg), key, version, checksumMode: true, ct);
        return CaseEvaluator.EvaluatePositive(head.Response, head.ContentLength == body.LongLength && head.ChecksumSha256Base64 == Payloads.Sha256Base64(body));
    }
}
