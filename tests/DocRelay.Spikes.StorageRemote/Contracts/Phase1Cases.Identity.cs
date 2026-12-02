using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Results;
using static DocRelay.Spikes.StorageRemote.Clients.RoleAlias;

namespace DocRelay.Spikes.StorageRemote.Contracts;

/// <summary>IAM, configuration and KMS-path cases (matrix §2: RV-07.2, RV-07.5, RV-10.4, RV-15, RV-19, RV-22.1,
/// RV-27.2, RV-27.3, RV-31.1, RV-34.1, RV-35, RV-36.1, RV-36.2a). A sandbox-boundary denial is recorded as the
/// real result only; it is never presented as proof that the production role policy alone denies.</summary>
public static partial class Phase1Cases
{
    private static readonly RoleAlias[] RuntimeRoles = [Upl, UplAlt, Sv, SvDisc, Pe, Dl, Api, Del];

    private static IReadOnlyList<IContractCase> IdentityCases { get; } =
    [
        Case("RV-07.2", [.. RuntimeRoles, Obs], Rv07_2),
        Case("RV-07.5", [Upl, Pe, Sv, Obs], Rv07_5),
        Case("RV-10.4", [Obs], Rv10_4),
        Case("RV-15.1", [Obs], Rv15_1),
        Case("RV-15.2", [Upl, Del, Sv, SvDisc, Pe, Dl, Api, UplAlt, Obs], Rv15_2),
        Case("RV-15.3", [Upl, Gp, Sv], Rv15_3),
        Case("RV-19", [.. RuntimeRoles, Obs], Rv19),
        Case("RV-22.1", [Pe, Sv], Rv22_1),
        Case("RV-23f", [Obs], Rv23f),
        Case("RV-27.2", [Upl, Dl, Sv], Rv27_2),
        Case("RV-27.3", [Upl, Obs], Rv27_3),
        Case("RV-31.1", [Upl, Sv, Api], Rv31_1),
        Case("RV-34.1", [Upl, SvDisc, Sv], Rv34_1),
        Case("RV-35", [Upl, Sv], Rv35),
        Case("RV-36.1", [Upl, SvDisc, Sv, Api], Rv36_1),
        Case("RV-36.2a", [Upl, SvDisc, Del, Gp], Rv36_2a),
    ];

    // RV-07.2: no runtime role lists buckets (R18). Positive control: the observer (a test instrument) can.
    private static async Task<CaseOutcome> Rv07_2(CaseContext c, CancellationToken ct)
    {
        var (controlResponse, names) = await c.As(Obs).ListBucketsAsync($"drtest-{c.RunId}-", ct);
        var control = CaseEvaluator.EvaluatePositive(controlResponse, names is { Count: > 0 });
        var parts = new List<CaseOutcome> { control };
        foreach (var role in RuntimeRoles)
        {
            var (response, _) = await c.As(role).ListBucketsAsync($"drtest-{c.RunId}-", ct);
            parts.Add(CaseEvaluator.EvaluateNegative(control, response, Deny("ListBuckets without s3:ListAllMyBuckets is AccessDenied", AccessDenied), true));
        }

        return CaseEvaluator.Combine(parts);
    }

    // RV-07.5: write does not imply delete (R19).
    private static async Task<CaseOutcome> Rv07_5(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-07.5");
        var (control, version) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 751), ct);
        if (version is null)
        {
            return control;
        }

        var expectation = Deny("PutObject does not grant DeleteObject/DeleteObjectVersion", AccessDenied);
        var parts = new List<CaseOutcome> { control };
        foreach (var writer in new[] { Upl, Pe })
        {
            parts.Add(await NegativeWithUnchangedCount(c, control, Stg, key, () => c.As(writer).DeleteVersionAsync(c.Bucket(Stg), key, version, ct), expectation, ct));
            parts.Add(await NegativeWithUnchangedCount(c, control, Stg, key, () => c.As(writer).DeleteLatestAsync(c.Bucket(Stg), key, ct), expectation, ct));
        }

        return CaseEvaluator.Combine(parts);
    }

    private static async Task<CaseOutcome> ConfigMatches(CaseContext c, string logical, BucketConfigKind kind, Func<BucketConfigurationHashes, string?> expected, CancellationToken ct)
    {
        var bucket = c.Manifest.Buckets.Single(b => b.LogicalName == logical);
        var result = await c.As(Obs).GetBucketConfigAsync(bucket.Name, kind, ct);
        var want = expected(bucket.ConfigurationHashes);
        return CaseEvaluator.EvaluatePositive(result.Response,
            want is not null && result.CanonicalJson is not null && CanonicalJson.Sha256Hex(result.CanonicalJson) == want);
    }

    // RV-10.4: live staging CORS equals the reviewed document (drift check).
    private static Task<CaseOutcome> Rv10_4(CaseContext c, CancellationToken ct) => ConfigMatches(c, Stg, BucketConfigKind.Cors, h => h.Cors, ct);

    // RV-15.1 and RV-23f: lifecycle rules equal the reviewed document (current-version expiry > grant TTL is part of
    // the reviewed document; timing is not awaited).
    private static async Task<CaseOutcome> Rv15_1(CaseContext c, CancellationToken ct) => CaseEvaluator.Combine(
    [
        await ConfigMatches(c, Stg, BucketConfigKind.Lifecycle, h => h.Lifecycle, ct),
        await ConfigMatches(c, Cln, BucketConfigKind.Lifecycle, h => h.Lifecycle, ct),
        await ConfigMatches(c, Exp, BucketConfigKind.Lifecycle, h => h.Lifecycle, ct),
    ]);

    private static Task<CaseOutcome> Rv23f(CaseContext c, CancellationToken ct) => ConfigMatches(c, Stg, BucketConfigKind.Lifecycle, h => h.Lifecycle, ct);

    // RV-15.2: exact-version deletion only by the deletion identity (gp and cleanup are exempt by design).
    private static async Task<CaseOutcome> Rv15_2(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-15.2");
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 1521), ct);
        var (seed2, other) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 1522), ct);
        if (version is null || other is null)
        {
            return CaseEvaluator.Combine([seed, seed2]);
        }

        var parts = new List<CaseOutcome>();
        foreach (var role in new[] { Upl, UplAlt, Sv, SvDisc, Pe, Dl, Api })
        {
            parts.Add(await NegativeWithUnchangedCount(c, seed, Stg, key, () => c.As(role).DeleteVersionAsync(c.Bucket(Stg), key, version, ct),
                Deny("only the deletion identity may delete versions", AccessDenied), ct));
        }

        var deleted = await c.As(Del).DeleteVersionAsync(c.Bucket(Stg), key, version, ct);
        var remaining = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, other, ct);
        parts.Insert(0, CaseEvaluator.EvaluatePositive(deleted, remaining.Response.Kind == ResponseKind.Success && await c.CountVersionsAsync(Stg, key, ct) == 1));
        return CaseEvaluator.Combine(parts);
    }

    // RV-15.3: a delete marker does not remove the pinned version.
    private static async Task<CaseOutcome> Rv15_3(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-15.3");
        var body = Payloads.Synthetic(64, 1531);
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, body, ct);
        if (version is null)
        {
            return seed;
        }

        var marker = await c.As(Gp).DeleteLatestAsync(c.Bucket(Stg), key, ct);
        var pinned = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, version, ct);
        var latest = await c.As(Gp).GetLatestAsync(c.Bucket(Stg), key, ct);

        // The delete-marker response header is only visible on the raw request path (SDK exceptions carry no
        // headers): the same latest GET through a gp grant must be 404 with x-amz-delete-marker: true.
        var gp = c.As(Gp);
        var raw = await gp.SendGrantAsync(gp.PresignLatestGetForMarkerCheck(c.Bucket(Stg), key, TimeSpan.FromMinutes(2)),
            new GrantRequest(GrantMutation.None, null, null, null, BodyMode.ContentLength, null), ct);
        var latestNegative = CaseEvaluator.EvaluateNegative(seed, latest.Response, Deny("latest GET after a delete marker is 404", (404, ErrorCodes.NoSuchKey)), true);
        var header = CaseEvaluator.EvaluateNegative(seed, raw.Response, Deny("latest GET after a delete marker is 404", (404, ErrorCodes.NoSuchKey)), raw.DeleteMarker == true);
        return CaseEvaluator.Combine(
        [
            CaseEvaluator.EvaluatePositive(marker, true),
            CaseEvaluator.EvaluatePositive(pinned.Response, pinned.Body?.AsSpan().SequenceEqual(body) == true),
            latestNegative,
            header with { Reason = $"{header.Reason}; x-amz-delete-marker: {(raw.DeleteMarker == true ? "true" : "absent")}" },
        ]);
    }

    // RV-19: no runtime role lists keys or versions. Positive control: the observer can.
    private static async Task<CaseOutcome> Rv19(CaseContext c, CancellationToken ct)
    {
        var control = CaseEvaluator.EvaluatePositive((await c.As(Obs).CountVersionsAsync(c.Bucket(Stg), "ws/", ct)).Response, true);
        var parts = new List<CaseOutcome> { control };
        var expectation = Deny("runtime roles have no s3:ListBucket/ListBucketVersions", AccessDenied);
        foreach (var role in RuntimeRoles)
        {
            foreach (var bucket in new[] { Stg, Cln, Exp })
            {
                parts.Add(CaseEvaluator.EvaluateNegative(control, await c.As(role).ListObjectsAsync(c.Bucket(bucket), "ws/", ct), expectation, true));
                parts.Add(CaseEvaluator.EvaluateNegative(control, (await c.As(role).CountVersionsAsync(c.Bucket(bucket), "ws/", ct)).Response, expectation, true));
            }
        }

        return CaseEvaluator.Combine(parts);
    }

    // RV-22.1: scan/verify cannot read, list or delete in clean. Positive control: sv reads staging by version.
    private static async Task<CaseOutcome> Rv22_1(CaseContext c, CancellationToken ct)
    {
        var stagingKey = c.NewKey("RV-22.1");
        var (seed, stagingVersion) = await c.SeedAsync(Upl, Stg, stagingKey, Payloads.Synthetic(64, 2211), ct);
        if (stagingVersion is null)
        {
            return seed;
        }

        var control = CaseEvaluator.EvaluatePositive((await c.As(Sv).GetVersionAsync(c.Bucket(Stg), stagingKey, stagingVersion, ct)).Response, true);
        var (cleanCopy, cleanVersion, cleanKey) = await SeedCleanAsync(c, "RV-22.1", ct);
        if (cleanVersion is null)
        {
            return CaseEvaluator.Combine([control, cleanCopy]);
        }

        var sv = c.As(Sv);
        return CaseEvaluator.Combine(
        [
            control,
            CaseEvaluator.EvaluateNegative(control, (await sv.GetVersionAsync(c.Bucket(Cln), cleanKey, cleanVersion, ct)).Response, Deny("sv has no clean access", AccessDenied), true),
            CaseEvaluator.EvaluateNegative(control, (await sv.HeadAsync(c.Bucket(Cln), cleanKey, cleanVersion, false, ct)).Response, Deny("HEAD denials carry no error body", HeadDenied), true),
            CaseEvaluator.EvaluateNegative(control, await sv.ListObjectsAsync(c.Bucket(Cln), "ws/", ct), Deny("sv cannot list clean", AccessDenied), true),
            await NegativeWithUnchangedCount(c, control, Cln, cleanKey, () => sv.DeleteVersionAsync(c.Bucket(Cln), cleanKey, cleanVersion, ct), Deny("sv cannot delete clean versions", AccessDenied), ct),
        ]);
    }

    // RV-27.2: the download signer cannot read staging objects (the IAM or KMS layer refuses; attribution recorded).
    private static async Task<CaseOutcome> Rv27_2(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-27.2");
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 2721), ct);
        if (version is null)
        {
            return seed;
        }

        var control = CaseEvaluator.EvaluatePositive((await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, version, ct)).Response, true);
        return CaseEvaluator.Combine(
        [
            control,
            CaseEvaluator.EvaluateNegative(control, (await c.As(Dl).GetVersionAsync(c.Bucket(Stg), key, version, ct)).Response,
                Deny("dl has neither S3 nor K-STG permission on staging", AccessDenied), true),
        ]);
    }

    // RV-27.3: a PUT naming another KMS key is denied by the bucket policy. Positive control: the same request
    // under rv27-control/ (excepted from the bucket-policy condition) succeeds, so only the prefix differs.
    private static async Task<CaseOutcome> Rv27_3(CaseContext c, CancellationToken ct)
    {
        var decoy = c.KeyArn("K-DEC");
        var body = Payloads.Synthetic(64, 2731);
        var stagingKeyPut = await c.As(Upl).PutAsync(new PutRequest(c.Bucket(Stg), c.NewKey("RV-27.3-kstg"), body, Payloads.Sha256Base64(body), c.KeyArn("K-STG")), ct);
        var stagingKeyControl = CaseEvaluator.EvaluatePositive(stagingKeyPut.Response, Payloads.IsConcreteVersion(stagingKeyPut.VersionId));
        var controlPut = await c.As(Upl).PutAsync(new PutRequest(c.Bucket(Stg), $"rv27-control/{c.RunId}/{Guid.NewGuid():N}", body, Payloads.Sha256Base64(body), decoy), ct);
        var control = CaseEvaluator.EvaluatePositive(controlPut.Response, Payloads.IsConcreteVersion(controlPut.VersionId));
        var key = c.NewKey("RV-27.3");
        return CaseEvaluator.Combine(
        [
            stagingKeyControl,
            control,
            await NegativeWithUnchangedCount(c, control, Stg, key,
                async () => (await c.As(Upl).PutAsync(new PutRequest(c.Bucket(Stg), key, body, Payloads.Sha256Base64(body), decoy), ct)).Response,
                DenyAttributed("the staging bucket policy denies a named non-staging key", [DenyDetail.ExplicitDenyResourcePolicy], AccessDenied), ct),
        ]);
    }

    // RV-31.1: the API composite role and the upload signer cannot GET, HEAD or HEAD-checksum staging objects.
    private static async Task<CaseOutcome> Rv31_1(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-31.1");
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 3111), ct);
        if (version is null)
        {
            return seed;
        }

        var control = CaseEvaluator.EvaluatePositive((await c.As(Sv).HeadAsync(c.Bucket(Stg), key, version, true, ct)).Response, true);
        var parts = new List<CaseOutcome> { control };
        foreach (var role in new[] { Api, Upl })
        {
            var port = c.As(role);
            parts.Add(CaseEvaluator.EvaluateNegative(control, (await port.GetVersionAsync(c.Bucket(Stg), key, version, ct)).Response, Deny("no staging read", AccessDenied), true));
            parts.Add(CaseEvaluator.EvaluateNegative(control, (await port.HeadAsync(c.Bucket(Stg), key, version, false, ct)).Response, Deny("no staging HEAD", HeadDenied), true));
            parts.Add(CaseEvaluator.EvaluateNegative(control, (await port.HeadAsync(c.Bucket(Stg), key, version, true, ct)).Response, Deny("no staging HEAD with checksum mode", HeadDenied), true));
        }

        return CaseEvaluator.Combine(parts);
    }

    // RV-35: HEAD ?versionId with only s3:GetObjectVersion succeeds; plain HEAD with only that permission fails.
    private static async Task<CaseOutcome> Rv35(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-35");
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 3501), ct);
        if (version is null)
        {
            return seed;
        }

        var control = CaseEvaluator.EvaluatePositive((await c.As(Sv).HeadAsync(c.Bucket(Stg), key, version, false, ct)).Response, true);
        return CaseEvaluator.Combine(
        [
            control,
            CaseEvaluator.EvaluateNegative(control, (await c.As(Sv).HeadAsync(c.Bucket(Stg), key, null, false, ct)).Response,
                Deny("INFERRED: plain HEAD needs s3:GetObject", HeadDenied), true),
        ]);
    }

    // RV-34.1 / RV-36.1: discovery (HEAD without versionId) works only for the role holding s3:GetObject.
    private static async Task<CaseOutcome> Discovery(CaseContext c, string caseId, RoleAlias[] denied, CancellationToken ct)
    {
        var key = c.NewKey(caseId);
        var body = Payloads.Synthetic(96, caseId.GetHashCode(StringComparison.Ordinal));
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, body, ct);
        if (version is null)
        {
            return seed;
        }

        var head = await c.As(SvDisc).HeadAsync(c.Bucket(Stg), key, null, true, ct);
        var control = CaseEvaluator.EvaluatePositive(head.Response,
            head.VersionId == version && head.ContentLength == body.LongLength && head.ChecksumSha256Base64 == Payloads.Sha256Base64(body));
        var parts = new List<CaseOutcome> { control };
        foreach (var role in denied)
        {
            parts.Add(CaseEvaluator.EvaluateNegative(control, (await c.As(role).HeadAsync(c.Bucket(Stg), key, null, true, ct)).Response,
                Deny("discovery is reserved to the s3:GetObject holder", HeadDenied), true));
        }

        return CaseEvaluator.Combine(parts);
    }

    private static Task<CaseOutcome> Rv34_1(CaseContext c, CancellationToken ct) => Discovery(c, "RV-34.1", [Sv], ct);

    private static Task<CaseOutcome> Rv36_1(CaseContext c, CancellationToken ct) => Discovery(c, "RV-36.1", [Sv, Api], ct);

    // RV-36.2a: native identification of null, empty and deleted version ids and delete markers (characterization).
    private static async Task<CaseOutcome> Rv36_2a(CaseContext c, CancellationToken ct)
    {
        var key = c.NewKey("RV-36.2a");
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 3621), ct);
        var (seed2, second) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(64, 3622), ct);
        if (version is null || second is null)
        {
            return CaseEvaluator.Combine([seed, seed2]);
        }

        var disc = c.As(SvDisc);
        var nullId = await disc.HeadAsync(c.Bucket(Stg), key, "null", false, ct);
        await c.As(Del).DeleteVersionAsync(c.Bucket(Stg), key, version, ct);
        var deletedId = await disc.HeadAsync(c.Bucket(Stg), key, version, false, ct);
        await c.As(Gp).DeleteLatestAsync(c.Bucket(Stg), key, ct);
        var marker = await disc.HeadAsync(c.Bucket(Stg), key, null, false, ct);
        return CaseEvaluator.Combine(
        [
            CaseEvaluator.Characterize(nullId.Response, $"HEAD versionId=null → {nullId.Response.HttpStatus}"),
            CaseEvaluator.Characterize(deletedId.Response, $"HEAD deleted version → {deletedId.Response.HttpStatus}"),
            CaseEvaluator.Characterize(marker.Response, $"HEAD latest after delete marker → {marker.Response.HttpStatus}, marker={marker.DeleteMarker}"),
        ]);
    }
}
