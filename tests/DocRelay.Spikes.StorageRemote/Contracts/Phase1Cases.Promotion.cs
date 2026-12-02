using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Results;
using static DocRelay.Spikes.StorageRemote.Clients.RoleAlias;

namespace DocRelay.Spikes.StorageRemote.Contracts;

/// <summary>
/// D8 provider-native subset (matrix §1a, §2: RV-22.2, RV-24a–f, 24g.0, 24g.1, 24h.1, RV-25.2). These cases test
/// native S3 tag gating and copy permissions only. A scan tag is NOT a malware verdict: application proof
/// validation, fencing and reconciliation are Category C/D (RV-24g.2, 24h.2, 24i) and R4 stays open. Whether
/// CopyObject evaluates source tags is UNKNOWN; RV-24b characterizes it instead of assuming a result.
/// </summary>
public static partial class Phase1Cases
{
    private const string ScanTag = "docrelay-scan";
    private const string ProofTag = "docrelay-scan-proof";

    private static IReadOnlyList<IContractCase> PromotionCases { get; } =
    [
        Case("RV-22.2", [Upl, Pe], Rv22_2),
        Case("RV-24a", [Upl, Sv, Pe], Rv24a),
        Case("RV-24b", [Upl, Pe], Rv24b),
        Case("RV-24c", [Upl, Sv, Pe, Gp, Obs], Rv24c),
        Case("RV-24d", [Upl, Sv, Pe], Rv24d),
        Case("RV-24e", [Upl, Sv, Pe, Gp], Rv24e),
        Case("RV-24f", [Upl, Sv, Pe], Rv24f),
        Case("RV-24g.0", [Upl, Sv, Pe], Rv24g0),
        Case("RV-24g.1", [Upl, Sv], Rv24g1),
        Case("RV-24h.1", [Upl, Sv, Pe], Rv24h1),
        Case("RV-25.2", [Pe, Dl, Sv, Upl, Gp, Obs], Rv25_2),
    ];

    private static Dictionary<string, string> CleanTags(string proofId) => new(StringComparer.Ordinal) { [ScanTag] = "clean", [ProofTag] = proofId };

    private static async Task<(CaseOutcome Outcome, string? Version, string Key)> SeedTaggedAsync(CaseContext c, string caseId, bool tag, CancellationToken ct)
    {
        var key = c.NewKey(caseId);
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(512, caseId.GetHashCode(StringComparison.Ordinal)), ct);
        if (version is null || !tag)
        {
            return (seed, version, key);
        }

        var tagged = await c.As(Sv).PutVersionTagsAsync(c.Bucket(Stg), key, version, CleanTags($"proof-{caseId}"), ct);
        return (CaseEvaluator.EvaluatePositive(tagged, true), version, key);
    }

    internal static async Task<(CaseOutcome Outcome, string? Version, string Key)> SeedCleanAsync(CaseContext c, string caseId, CancellationToken ct)
    {
        var (tagged, source, sourceKey) = await SeedTaggedAsync(c, caseId + "-src", tag: true, ct);
        if (source is null || tagged.Status != CaseStatus.Passed)
        {
            return (tagged, null, sourceKey);
        }

        var cleanKey = c.NewKey(caseId + "-clean");
        var copy = await c.As(Pe).CopyVersionAsync(c.Bucket(Stg), sourceKey, source, c.Bucket(Cln), cleanKey, ct);
        var outcome = CaseEvaluator.EvaluatePositive(copy.Response, Payloads.IsConcreteVersion(copy.VersionId));
        return (outcome, outcome.Status == CaseStatus.Passed ? copy.VersionId : null, cleanKey);
    }

    // RV-24a: the promoter reads a staging version only when tagged docrelay-scan=clean.
    private static async Task<CaseOutcome> Rv24a(CaseContext c, CancellationToken ct)
    {
        var (tagged, version, key) = await SeedTaggedAsync(c, "RV-24a", tag: true, ct);
        var (untaggedSeed, untagged, untaggedKey) = await SeedTaggedAsync(c, "RV-24a-untagged", tag: false, ct);
        if (version is null || untagged is null)
        {
            return CaseEvaluator.Combine([tagged, untaggedSeed]);
        }

        var control = CaseEvaluator.EvaluatePositive((await c.As(Pe).GetVersionAsync(c.Bucket(Stg), key, version, ct)).Response, true);
        return CaseEvaluator.Combine(
        [
            control,
            CaseEvaluator.EvaluateNegative(control, (await c.As(Pe).GetVersionAsync(c.Bucket(Stg), untaggedKey, untagged, ct)).Response,
                Deny("s3:ExistingObjectTag on GetObjectVersion refuses untagged versions", AccessDenied), true),
        ]);
    }

    // RV-22.2: the promoter cannot read untagged staging versions.
    private static async Task<CaseOutcome> Rv22_2(CaseContext c, CancellationToken ct)
    {
        var (tagged, taggedVersion, taggedKey) = await SeedTaggedAsync(c, "RV-22.2-tagged", tag: true, ct);
        var (seed, version, key) = await SeedTaggedAsync(c, "RV-22.2", tag: false, ct);
        if (version is null || taggedVersion is null)
        {
            return CaseEvaluator.Combine([tagged, seed]);
        }

        // Paired control: pe reads a TAGGED version; the only difference in the negative is the missing tag.
        var control = CaseEvaluator.EvaluatePositive((await c.As(Pe).GetVersionAsync(c.Bucket(Stg), taggedKey, taggedVersion, ct)).Response, true);
        return CaseEvaluator.Combine(
        [
            control,
            CaseEvaluator.EvaluateNegative(control, (await c.As(Pe).GetVersionAsync(c.Bucket(Stg), key, version, ct)).Response,
                Deny("untagged staging versions are not readable by pe", AccessDenied), true),
        ]);
    }

    // RV-24b: does CopyObject evaluate the SOURCE version's tags? UNKNOWN: characterized, never assumed.
    private static async Task<CaseOutcome> Rv24b(CaseContext c, CancellationToken ct)
    {
        var (tagged, taggedVersion, taggedKey) = await SeedTaggedAsync(c, "RV-24b-tagged", tag: true, ct);
        var (seed, version, key) = await SeedTaggedAsync(c, "RV-24b", tag: false, ct);
        if (version is null || taggedVersion is null)
        {
            return CaseEvaluator.Combine([tagged, seed]);
        }

        // Paired control: the same copy of a TAGGED source must succeed; otherwise a refusal says nothing about tags.
        var controlCopy = await c.As(Pe).CopyVersionAsync(c.Bucket(Stg), taggedKey, taggedVersion, c.Bucket(Cln), c.NewKey("RV-24b-control"), ct);
        var control = CaseEvaluator.EvaluatePositive(controlCopy.Response, Payloads.IsConcreteVersion(controlCopy.VersionId));
        if (control.Status != CaseStatus.Passed)
        {
            return new CaseOutcome(CaseStatus.Inconclusive, "tagged-source copy control did not pass: source-tag enforcement cause unproven");
        }

        var copy = await c.As(Pe).CopyVersionAsync(c.Bucket(Stg), key, version, c.Bucket(Cln), c.NewKey("RV-24b-clean"), ct);
        return CaseEvaluator.Characterize(copy.Response, copy.Response.Kind == ResponseKind.Success
            ? "CopyObject copied an UNTAGGED source: source tags are not enforced on copy; the D8 design must change (Phase 4)"
            : $"CopyObject of an untagged source refused ({copy.Response.HttpStatus} {copy.Response.ErrorCode}) while the tagged control succeeded");
    }

    // RV-24c: a non-copy PutObject to clean is denied for every principal by the clean bucket policy.
    private static async Task<CaseOutcome> Rv24c(CaseContext c, CancellationToken ct)
    {
        var (control, _, _) = await SeedCleanAsync(c, "RV-24c", ct);
        var key = c.NewKey("RV-24c-plain");
        var body = Payloads.Synthetic(64, 2431);
        var expectation = DenyAttributed("the clean bucket policy denies PutObject without x-amz-copy-source", [DenyDetail.ExplicitDenyResourcePolicy], AccessDenied);
        return CaseEvaluator.Combine(
        [
            control,
            await NegativeWithUnchangedCount(c, control, Cln, key, async () => (await c.As(Gp).PutAsync(new PutRequest(c.Bucket(Cln), key, body), ct)).Response, expectation, ct),
            await NegativeWithUnchangedCount(c, control, Cln, key, async () => (await c.As(Pe).PutAsync(new PutRequest(c.Bucket(Cln), key, body), ct)).Response, expectation, ct),
            await ForeignCopySourceAsync(c, control, body, expectation, ct),
        ]);
    }

    // Foreign copy source: pe may read export, but a copy whose source is NOT staging ws/* is denied into clean.
    private static async Task<CaseOutcome> ForeignCopySourceAsync(CaseContext c, CaseOutcome control, byte[] body, DenialExpectation expectation, CancellationToken ct)
    {
        var exportKey = $"exports/{c.RunId}/{Guid.NewGuid():N}";
        var export = await c.As(Pe).PutAsync(new PutRequest(c.Bucket(Exp), exportKey, body, Payloads.Sha256Base64(body), c.KeyArn("K-EXP")), ct);
        if (!Payloads.IsConcreteVersion(export.VersionId))
        {
            return CaseEvaluator.EvaluatePositive(export.Response, false) with { Reason = "foreign copy source could not be seeded" };
        }

        var destination = c.NewKey("RV-24c-foreign");
        return await NegativeWithUnchangedCount(c, control, Cln, destination,
            async () => (await c.As(Pe).CopyVersionAsync(c.Bucket(Exp), exportKey, export.VersionId!, c.Bucket(Cln), destination, ct)).Response, expectation, ct);
    }

    // RV-24d: a copy from an untagged, unrelated or other version is denied (depends on RV-24b).
    private static async Task<CaseOutcome> Rv24d(CaseContext c, CancellationToken ct)
    {
        // Positive control: the exact TAGGED version copies (SeedCleanAsync copies a tagged staging version).
        var (control, cleanVersion, cleanKey) = await SeedCleanAsync(c, "RV-24d", ct);
        var (seed, untagged, untaggedKey) = await SeedTaggedAsync(c, "RV-24d-untagged", tag: false, ct);
        var (taggedSeed, taggedVersion, sharedKey) = await SeedTaggedAsync(c, "RV-24d-versions", tag: true, ct);
        if (untagged is null || cleanVersion is null || taggedVersion is null)
        {
            return CaseEvaluator.Combine([control, seed, taggedSeed]);
        }

        // "Other version": a newer, untagged version of the SAME key whose older version is tagged.
        var (otherSeed, otherVersion) = await c.SeedAsync(Upl, Stg, sharedKey, Payloads.Synthetic(512, 2441), ct);
        if (otherVersion is null)
        {
            return CaseEvaluator.Combine([control, otherSeed]);
        }

        var deny = Deny("only the exact tagged staging version may be copied to clean", AccessDenied);
        async Task<CaseOutcome> Attempt(string sourceBucket, string sourceKey, string sourceVersion)
        {
            var destination = c.NewKey("RV-24d-clean");
            return await NegativeWithUnchangedCount(c, control, Cln, destination,
                async () => (await c.As(Pe).CopyVersionAsync(sourceBucket, sourceKey, sourceVersion, c.Bucket(Cln), destination, ct)).Response, deny, ct);
        }

        return CaseEvaluator.Combine(
        [
            control,
            await Attempt(c.Bucket(Stg), untaggedKey, untagged),
            await Attempt(c.Bucket(Cln), cleanKey, cleanVersion), // unrelated source bucket (clean → clean)
            await Attempt(c.Bucket(Stg), sharedKey, otherVersion),
        ]);
    }

    // RV-24e: only sv/sv-disc can put or delete staging tags (bucket policy + role policies).
    private static async Task<CaseOutcome> Rv24e(CaseContext c, CancellationToken ct)
    {
        var (control, version, key) = await SeedTaggedAsync(c, "RV-24e", tag: true, ct);
        if (version is null)
        {
            return control;
        }

        var parts = new List<CaseOutcome> { control };
        foreach (var role in new[] { Upl, Pe, Gp })
        {
            parts.Add(CaseEvaluator.EvaluateNegative(control,
                await c.As(role).PutVersionTagsAsync(c.Bucket(Stg), key, version, CleanTags("forged"), ct),
                Deny("refused: role layer (no tagging permission); the bucket-policy layer is NOT isolated (runbook §4.5 limitation)", AccessDenied), true));
            parts.Add(CaseEvaluator.EvaluateNegative(control,
                await c.As(role).DeleteVersionTagsAsync(c.Bucket(Stg), key, version, ct),
                Deny("refused: role layer only, bucket-policy layer not isolated", AccessDenied), true));
        }

        var after = await c.As(Sv).GetVersionTagsAsync(c.Bucket(Stg), key, version, ct);
        parts.Add(CaseEvaluator.EvaluatePositive(after.Response, after.Tags is { } t && t.GetValueOrDefault(ProofTag) == "proof-RV-24e"));
        return CaseEvaluator.Combine(parts);
    }

    // RV-24f: the copy returns ChecksumSHA256 and the clean version's HEAD checksum matches the source.
    private static async Task<CaseOutcome> Rv24f(CaseContext c, CancellationToken ct)
    {
        var (tagged, version, key) = await SeedTaggedAsync(c, "RV-24f", tag: true, ct);
        if (version is null)
        {
            return tagged;
        }

        var source = await c.As(Pe).HeadAsync(c.Bucket(Stg), key, version, true, ct);
        var cleanKey = c.NewKey("RV-24f-clean");
        var copy = await c.As(Pe).CopyVersionAsync(c.Bucket(Stg), key, version, c.Bucket(Cln), cleanKey, ct);
        if (!Payloads.IsConcreteVersion(copy.VersionId))
        {
            return CaseEvaluator.EvaluatePositive(copy.Response, false);
        }

        var clean = await c.As(Pe).HeadAsync(c.Bucket(Cln), cleanKey, copy.VersionId, true, ct);
        return CaseEvaluator.EvaluatePositive(clean.Response,
            source.ChecksumSha256Base64 is not null && copy.ChecksumSha256Base64 == source.ChecksumSha256Base64 && clean.ChecksumSha256Base64 == source.ChecksumSha256Base64);
    }

    // RV-24g.0: the promoter reads the proof-id tag of the exact version; the upload signer cannot.
    private static async Task<CaseOutcome> Rv24g0(CaseContext c, CancellationToken ct)
    {
        var (tagged, version, key) = await SeedTaggedAsync(c, "RV-24g.0", tag: true, ct);
        if (version is null)
        {
            return tagged;
        }

        var read = await c.As(Pe).GetVersionTagsAsync(c.Bucket(Stg), key, version, ct);
        var control = CaseEvaluator.EvaluatePositive(read.Response, read.Tags is { } t && t.GetValueOrDefault(ProofTag) == "proof-RV-24g.0");
        return CaseEvaluator.Combine(
        [
            control,
            CaseEvaluator.EvaluateNegative(control, (await c.As(Upl).GetVersionTagsAsync(c.Bucket(Stg), key, version, ct)).Response,
                Deny("upl cannot read tags", AccessDenied), true),
        ]);
    }

    // RV-24g.1: S3 accepts tag writes from any sv session, whatever its database lease state (characterization:
    // tags are not fenced; the database comparison is RV-24g.2 in Phase 3A).
    private static async Task<CaseOutcome> Rv24g1(CaseContext c, CancellationToken ct)
    {
        var (tagged, version, key) = await SeedTaggedAsync(c, "RV-24g.1", tag: true, ct);
        if (version is null)
        {
            return tagged;
        }

        // Two distinct sv sessions: the role session and a second session of the same role (its session policy
        // repeats sv's own permissions, so it narrows nothing). Both write tags concurrently, as a lease holder and
        // a stale worker would.
        var second = await c.NarrowedAsync(Sv, SessionPolicy(
            ["s3:GetObjectVersion", "s3:GetObjectVersionTagging", "s3:PutObjectVersionTagging", "s3:DeleteObjectVersionTagging"],
            [StagingObjects(c)], ["kms:Decrypt"], c.KeyArn("K-STG")), ct);
        var writes = await Task.WhenAll(
            c.As(Sv).PutVersionTagsAsync(c.Bucket(Stg), key, version, CleanTags("lease-holder"), ct),
            second.PutVersionTagsAsync(c.Bucket(Stg), key, version, CleanTags("stale-attempt"), ct));
        var observed = writes.FirstOrDefault(w => RemoteErrorClassifier.IsInfrastructure(w) || w.Kind == ResponseKind.NotAttempted) ?? writes[1];
        return CaseEvaluator.Characterize(observed, writes.All(w => w.Kind == ResponseKind.Success)
            ? "two concurrent sv sessions both wrote tags: S3 has no lease awareness (tags are not fenced)"
            : $"a concurrent tag write was refused ({writes[0].HttpStatus}/{writes[1].HttpStatus})");
    }

    // RV-24h.1: removing the tag makes the promoter's gated read fail.
    private static async Task<CaseOutcome> Rv24h1(CaseContext c, CancellationToken ct)
    {
        var (tagged, version, key) = await SeedTaggedAsync(c, "RV-24h.1", tag: true, ct);
        if (version is null)
        {
            return tagged;
        }

        var control = CaseEvaluator.EvaluatePositive((await c.As(Pe).GetVersionAsync(c.Bucket(Stg), key, version, ct)).Response, true);
        var removed = await c.As(Sv).DeleteVersionTagsAsync(c.Bucket(Stg), key, version, ct);
        return CaseEvaluator.Combine(
        [
            control,
            CaseEvaluator.EvaluatePositive(removed, true),
            CaseEvaluator.EvaluateNegative(control, (await c.As(Pe).GetVersionAsync(c.Bucket(Stg), key, version, ct)).Response,
                Deny("after tag removal the tag-gated read is refused", AccessDenied), true),
        ]);
    }

    // RV-25.2: pe writes and reads back export with K-EXP; dl/sv/upl are refused by S3; gp (S3 allowed, no K-EXP)
    // isolates the KMS layer.
    private static async Task<CaseOutcome> Rv25_2(CaseContext c, CancellationToken ct)
    {
        var key = $"exports/{c.RunId}/{Guid.NewGuid():N}";
        var body = Payloads.Synthetic(256, 2521);
        var put = await c.As(Pe).PutAsync(new PutRequest(c.Bucket(Exp), key, body, Payloads.Sha256Base64(body), c.KeyArn("K-EXP")), ct);
        if (!Payloads.IsConcreteVersion(put.VersionId))
        {
            return CaseEvaluator.EvaluatePositive(put.Response, false);
        }

        var readBack = await c.As(Pe).GetVersionAsync(c.Bucket(Exp), key, put.VersionId!, ct);
        var control = CaseEvaluator.EvaluatePositive(readBack.Response, readBack.Body?.AsSpan().SequenceEqual(body) == true);
        var parts = new List<CaseOutcome> { control };
        foreach (var role in new[] { Dl, Sv, Upl })
        {
            parts.Add(CaseEvaluator.EvaluateNegative(control, (await c.As(role).GetVersionAsync(c.Bucket(Exp), key, put.VersionId!, ct)).Response,
                Deny("no S3 permission on export", AccessDenied), true));
        }

        parts.Add(CaseEvaluator.EvaluateNegative(control, (await c.As(Gp).GetVersionAsync(c.Bucket(Exp), key, put.VersionId!, ct)).Response,
            DenyAttributed("S3 allowed but no K-EXP permission: the KMS layer refuses", [DenyDetail.KmsDenied], AccessDenied, (403, ErrorCodes.KmsAccessDenied)), true));

        // PUT negatives: dl, sv and upl cannot write export; nothing is stored.
        foreach (var role in new[] { Dl, Sv, Upl })
        {
            var target = $"exports/{c.RunId}/{Guid.NewGuid():N}";
            parts.Add(await NegativeWithUnchangedCount(c, control, Exp, target,
                async () => (await c.As(role).PutAsync(new PutRequest(c.Bucket(Exp), target, body, Payloads.Sha256Base64(body)), ct)).Response,
                Deny("no S3 write permission on export", AccessDenied), ct));
        }

        // Key identity: the stored version is SSE-KMS with K-EXP (and a Bucket Key); K-EXP is an enabled,
        // rotating customer key in this account (observer, KMS DescribeKey/GetKeyRotationStatus).
        var head = await c.As(Pe).HeadAsync(c.Bucket(Exp), key, put.VersionId, false, ct);
        parts.Add(CaseEvaluator.EvaluatePositive(head.Response, head.EncryptionKeyArn == c.KeyArn("K-EXP") && head.BucketKeyEnabled == true));
        if (c.KeyFacts is null)
        {
            parts.Add(CaseOutcome.Blocked("KMS key reader unavailable"));
        }
        else
        {
            var (response, facts) = await c.KeyFacts.ReadKeyAsync(c.KeyArn("K-EXP"), ct);
            parts.Add(CaseEvaluator.EvaluatePositive(response, facts is { Enabled: true, RotationEnabled: true, InManifestAccount: true, SymmetricCustomerKey: true }));
        }

        return CaseEvaluator.Combine(parts);
    }
}
