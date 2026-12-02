using System.Text.Json;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Results;
using static DocRelay.Spikes.StorageRemote.Clients.RoleAlias;

namespace DocRelay.Spikes.StorageRemote.Contracts;

/// <summary>
/// Cases that need the approved control-plane clients or session-policy narrowing (matrix §2: RV-07.1, RV-07.3,
/// RV-08, RV-25.1, RV-26, RV-27.1, RV-29). Session policies only NARROW a role for one session; the harness never
/// changes an IAM, bucket or key policy. Every expectation is a hypothesis until observed on AWS.
/// </summary>
public static partial class Phase1Cases
{
    private static IReadOnlyList<IContractCase> ControlCases { get; } =
    [
        Case("RV-29", [Obs, Upl, Sv], Rv29),
        Case("RV-26", [Upl, Kp, KpNoDecrypt, Api], Rv26),
        Case("RV-27.1", [Upl, Kp], Rv27_1),
        Case("RV-25.1", [Upl, Sv, Pe, Dl, Del, Gp, KpNoDecrypt], Rv25_1),
        Case("RV-07.1", [Upl, Sv, Pe, Dl, Del, Api, Gp, Obs], Rv07_1),
        Case("RV-07.3", [Upl, UplAlt, Sv, SvDisc, Pe, Dl, Api, Del, Obs], Rv07_3),
        Case("RV-08", [Gp, Upl, Obs], Rv08),
    ];

    private static readonly (int, string) KmsCodeViaS3 = (403, ErrorCodes.AccessDenied);

    /// <summary>A session policy (Allow only) for S3 actions on object resources and KMS actions on one key.</summary>
    internal static string SessionPolicy(IEnumerable<string> s3Actions, IEnumerable<string> s3Resources, IEnumerable<string> kmsActions, string keyArn)
    {
        var statements = new List<object> { new { Effect = "Allow", Action = s3Actions.ToArray(), Resource = s3Resources.ToArray() } };
        var kms = kmsActions.ToArray();
        if (kms.Length > 0)
        {
            statements.Add(new { Effect = "Allow", Action = kms, Resource = keyArn });
        }

        return JsonSerializer.Serialize(new { Version = "2012-10-17", Statement = statements });
    }

    private static string StagingObjects(CaseContext c) => $"arn:aws:s3:::{c.Bucket(Stg)}/ws/*";

    // ------------------------------------------------------------------ RV-29
    // Default encryption is SSE-KMS with the manifest key and a Bucket Key on every run bucket; each key is an
    // enabled symmetric customer key in this account with rotation on; a HEAD by version shows SSE-KMS, the key and
    // the Bucket Key. Key ARNs are compared in memory and never written to evidence.
    private static async Task<CaseOutcome> Rv29(CaseContext c, CancellationToken ct)
    {
        if (c.KeyFacts is null)
        {
            return CaseOutcome.Blocked("KMS key reader unavailable");
        }

        var parts = new List<CaseOutcome>();
        foreach (var bucket in c.Manifest.Buckets)
        {
            var keyArn = c.KeyArn(bucket.KmsKeyLogicalName);
            var config = await c.As(Obs).GetBucketConfigAsync(bucket.Name, BucketConfigKind.Encryption, ct);
            parts.Add(CaseEvaluator.EvaluatePositive(config.Response, EncryptionMatches(config.CanonicalJson, keyArn)) with
            {
                Reason = $"{bucket.LogicalName} default encryption: SSE-KMS with the manifest key and Bucket Key",
            });
            var (response, facts) = await c.KeyFacts.ReadKeyAsync(keyArn, ct);
            parts.Add(CaseEvaluator.EvaluatePositive(response, facts is { Enabled: true, RotationEnabled: true, InManifestAccount: true, SymmetricCustomerKey: true }) with
            {
                Reason = $"{bucket.KmsKeyLogicalName}: enabled, rotation on, this account, symmetric customer key",
            });
        }

        var key = c.NewKey("RV-29");
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, Payloads.Synthetic(256, 2901), ct);
        if (version is null)
        {
            return CaseEvaluator.Combine([.. parts, seed]);
        }

        var head = await c.As(Sv).HeadAsync(c.Bucket(Stg), key, version, false, ct);
        parts.Add(CaseEvaluator.EvaluatePositive(head.Response, head.EncryptionKeyArn == c.KeyArn("K-STG") && head.BucketKeyEnabled == true));
        return CaseEvaluator.Combine(parts);
    }

    private static bool EncryptionMatches(string? canonicalJson, string keyArn)
    {
        if (canonicalJson is null)
        {
            return false;
        }

        using var doc = JsonDocument.Parse(canonicalJson);
        var rules = doc.RootElement.GetProperty("rules");
        return rules.GetArrayLength() == 1
            && rules[0].GetProperty("sseAlgorithm").GetString() == "aws:kms"
            && rules[0].GetProperty("kmsMasterKeyId").GetString() == keyArn
            && rules[0].GetProperty("bucketKeyEnabled").ValueKind == JsonValueKind.True;
    }

    // ------------------------------------------------------------------ RV-26
    // Minimum KMS and S3 permissions for exact-version checksum retrieval. Positive fixture: a synthetic object
    // written by upl in this run with known version id, bytes and SHA-256 (no dependency on RV-05.4). kp is narrowed
    // per combination by a session policy: KMS {none, Decrypt, GenerateDataKey, both} × with/without
    // s3:GetObjectVersionAttributes, for HEAD-with-checksum by version and GetObjectAttributes by version.
    // Cross-check: kp-nodecrypt (no KMS in its role or key policy) must behave like the narrowed "none" session.
    // The api role is always denied. Decision (runbook §6.3 stop rule): PASSED only if a combination inside the
    // designed sv permissions (no KMS, or Decrypt only) retrieves the checksum; FAILED if only GenerateDataKey
    // combinations work or none works while the unnarrowed control works. Never broadened to make a test pass.
    private static readonly (string Name, string[] Actions)[] KmsCombinations =
    [
        ("none", []),
        ("Decrypt", ["kms:Decrypt"]),
        ("GenerateDataKey", ["kms:GenerateDataKey"]),
        ("both", ["kms:Decrypt", "kms:GenerateDataKey"]),
    ];

    private static async Task<CaseOutcome> Rv26(CaseContext c, CancellationToken ct)
    {
        var body = Payloads.Synthetic(1024, 2601);
        var sha = Payloads.Sha256Base64(body);
        var key = c.NewKey("RV-26");
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, body, ct);
        if (version is null)
        {
            return seed;
        }

        var bucket = c.Bucket(Stg);
        var fullHead = await c.As(Kp).HeadAsync(bucket, key, version, true, ct);
        var control = CaseEvaluator.EvaluatePositive(fullHead.Response, fullHead.ChecksumSha256Base64 == sha);
        if (control.Status != CaseStatus.Passed)
        {
            return new CaseOutcome(CaseStatus.Inconclusive, "the unnarrowed kp positive control did not retrieve the checksum", control.HttpStatus, control.ErrorCode, control.Detail);
        }

        var results = new Dictionary<(string Kms, bool Attr), (bool? Head, bool? Attributes)>();
        foreach (var (name, actions) in KmsCombinations)
        {
            foreach (var withAttribute in new[] { false, true })
            {
                string[] s3 = withAttribute
                    ? ["s3:GetObject", "s3:GetObjectVersion", "s3:GetObjectAttributes", "s3:GetObjectVersionAttributes"]
                    : ["s3:GetObject", "s3:GetObjectVersion", "s3:GetObjectAttributes"];
                var session = await c.NarrowedAsync(Kp, SessionPolicy(s3, [StagingObjects(c)], actions, c.KeyArn("K-STG")), ct);
                var head = await session.HeadAsync(bucket, key, version, true, ct);
                var attributes = await session.GetObjectAttributesAsync(bucket, key, version, ct);
                results[(name, withAttribute)] = (Observed(head.Response, head.ChecksumSha256Base64 == sha), Observed(attributes.Response, attributes.ChecksumSha256Base64 == sha));
            }
        }

        var noDecryptHead = await c.As(KpNoDecrypt).HeadAsync(bucket, key, version, true, ct);
        var noDecryptAttributes = await c.As(KpNoDecrypt).GetObjectAttributesAsync(bucket, key, version, ct);
        var crossCheck = (Observed(noDecryptHead.Response, noDecryptHead.ChecksumSha256Base64 == sha), Observed(noDecryptAttributes.Response, noDecryptAttributes.ChecksumSha256Base64 == sha));
        var api = CaseEvaluator.EvaluateNegative(control, (await c.As(Api).HeadAsync(bucket, key, version, true, ct)).Response, Deny("the api role never reads staging", HeadDenied), true);

        var table = string.Join("; ", results.Select(r => $"{r.Key.Kms}{(r.Key.Attr ? "+attr" : "")}: HEAD={Show(r.Value.Head)} GOA={Show(r.Value.Attributes)}"));
        if (results.Values.Any(v => v.Head is null || v.Attributes is null) || crossCheck.Item1 is null || crossCheck.Item2 is null)
        {
            return new CaseOutcome(CaseStatus.Inconclusive, $"an observation was not attributable (infrastructure or unexpected code): {table}");
        }

        if (crossCheck != (results[("none", true)].Head, results[("none", true)].Attributes))
        {
            return new CaseOutcome(CaseStatus.Inconclusive, $"session-policy narrowing did not match the real absence of KMS permission (kp-nodecrypt): {table}");
        }

        if (api.Status != CaseStatus.Passed)
        {
            return api with { Reason = $"api role: {api.Reason}; {table}" };
        }

        var designHead = results[("none", false)].Head == true || results[("none", true)].Head == true || results[("Decrypt", false)].Head == true || results[("Decrypt", true)].Head == true;
        var anyHead = results.Values.Any(v => v.Head == true);
        var minimum = KmsCombinations.Select(k => k.Name).First(name => results[(name, false)].Head == true || results[(name, true)].Head == true || name == "both");
        return designHead
            ? new CaseOutcome(CaseStatus.Passed, $"minimum for HEAD checksum by version: {minimum} (within the sv design); {table}")
            : new CaseOutcome(CaseStatus.Failed, anyHead
                ? $"checksum retrieval needs GenerateDataKey: outside the sv design (Decrypt alone insufficient); {table}"
                : $"no combination retrieved the checksum while the unnarrowed control did; {table}");

        static bool? Observed(ProviderResponse r, bool matches) =>
            r.Kind == ResponseKind.Success ? matches ? true : null
            : r.Kind == ResponseKind.ProviderError && r.HttpStatus is 403 ? false
            : null;

        static string Show(bool? v) => v switch { true => "ok", false => "denied", null => "?" };
    }

    // ------------------------------------------------------------------ RV-27.1
    // A session without key permission fails PUT, GET and HEAD-checksum. Each negative is paired with a session that
    // differs ONLY by the KMS action, so the refusal is attributable to the key permission (runbook §6.3); GET and
    // PUT refusals must also name KMS.
    private static async Task<CaseOutcome> Rv27_1(CaseContext c, CancellationToken ct)
    {
        var body = Payloads.Synthetic(512, 2711);
        var sha = Payloads.Sha256Base64(body);
        var key = c.NewKey("RV-27.1");
        var (seed, version) = await c.SeedAsync(Upl, Stg, key, body, ct);
        if (version is null)
        {
            return seed;
        }

        var keyArn = c.KeyArn("K-STG");
        string[] reads = ["s3:GetObject", "s3:GetObjectVersion"];
        var withKms = await c.NarrowedAsync(Kp, SessionPolicy(reads, [StagingObjects(c)], ["kms:Decrypt"], keyArn), ct);
        var noKms = await c.NarrowedAsync(Kp, SessionPolicy(reads, [StagingObjects(c)], [], keyArn), ct);
        var bucket = c.Bucket(Stg);
        var kmsDenial = DenyAttributed("S3 refuses with a KMS AccessDenied naming kms:Decrypt / kms:GenerateDataKey", [DenyDetail.KmsDenied], KmsCodeViaS3);

        var get = await withKms.GetVersionAsync(bucket, key, version, ct);
        var getControl = CaseEvaluator.EvaluatePositive(get.Response, get.Body?.AsSpan().SequenceEqual(body) == true);
        var head = await withKms.HeadAsync(bucket, key, version, true, ct);
        var headControl = CaseEvaluator.EvaluatePositive(head.Response, head.ChecksumSha256Base64 == sha);

        var writer = await c.NarrowedAsync(Upl, SessionPolicy(["s3:PutObject"], [StagingObjects(c)], ["kms:GenerateDataKey"], keyArn), ct);
        var writerNoKms = await c.NarrowedAsync(Upl, SessionPolicy(["s3:PutObject"], [StagingObjects(c)], [], keyArn), ct);
        var put = await writer.PutAsync(new PutRequest(bucket, c.NewKey("RV-27.1-put"), body, sha), ct);
        var putControl = CaseEvaluator.EvaluatePositive(put.Response, Payloads.IsConcreteVersion(put.VersionId));
        var putKey = c.NewKey("RV-27.1-put-nokms");
        return CaseEvaluator.Combine(
        [
            getControl,
            headControl,
            putControl,
            CaseEvaluator.EvaluateNegative(getControl, (await noKms.GetVersionAsync(bucket, key, version, ct)).Response, kmsDenial, true),
            CaseEvaluator.EvaluateNegative(headControl, (await noKms.HeadAsync(bucket, key, version, true, ct)).Response,
                Deny("HEAD-checksum without kms:Decrypt is refused; attributed by the paired session (only the KMS action differs)", HeadDenied), true),
            await NegativeWithUnchangedCount(c, putControl, Stg, putKey, async () => (await writerNoKms.PutAsync(new PutRequest(bucket, putKey, body, sha), ct)).Response, kmsDenial, ct),
        ]);
    }

    // ------------------------------------------------------------------ RV-25.1
    // Per-role KMS boundaries. Designed paths must work; cross-key uses that S3 permits must fail in KMS.
    // PARTIAL: for upl, sv, pe and dl, every cross-key use is refused by S3 role scope before KMS is evaluated,
    // so it cannot be attributed to KMS without new session-policy probes (registry reason).
    private static async Task<CaseOutcome> Rv25_1(CaseContext c, CancellationToken ct)
    {
        var parts = new List<CaseOutcome>();
        var body = Payloads.Synthetic(256, 2511);
        var key = c.NewKey("RV-25.1");
        var (uplPut, version) = await c.SeedAsync(Upl, Stg, key, body, ct);
        parts.Add(uplPut with { Reason = "upl PUT staging (GenerateDataKey K-STG)" });
        if (version is null)
        {
            return CaseEvaluator.Combine(parts);
        }

        var svRead = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), key, version, ct);
        parts.Add(CaseEvaluator.EvaluatePositive(svRead.Response, svRead.Body?.AsSpan().SequenceEqual(body) == true));
        var (clean, cleanVersion, cleanKey) = await SeedCleanAsync(c, "RV-25.1", ct);
        parts.Add(clean);
        if (cleanVersion is not null)
        {
            var dlRead = await c.As(Dl).GetVersionAsync(c.Bucket(Cln), cleanKey, cleanVersion, ct);
            parts.Add(CaseEvaluator.EvaluatePositive(dlRead.Response, dlRead.Body is not null));
        }

        var exportKey = c.NewKey("RV-25.1-export");
        var export = await c.As(Pe).PutAsync(new PutRequest(c.Bucket(Exp), exportKey, body, Payloads.Sha256Base64(body), c.KeyArn("K-EXP")), ct);
        var exportControl = CaseEvaluator.EvaluatePositive(export.Response, Payloads.IsConcreteVersion(export.VersionId));
        parts.Add(exportControl);
        if (export.VersionId is { } exportVersion && exportControl.Status == CaseStatus.Passed)
        {
            var peRead = await c.As(Pe).GetVersionAsync(c.Bucket(Exp), exportKey, exportVersion, ct);
            var peControl = CaseEvaluator.EvaluatePositive(peRead.Response, peRead.Body?.AsSpan().SequenceEqual(body) == true);
            parts.Add(peControl);
            parts.Add(CaseEvaluator.EvaluateNegative(peControl, (await c.As(Gp).GetVersionAsync(c.Bucket(Exp), exportKey, exportVersion, ct)).Response,
                DenyAttributed("gp holds S3 access but no K-EXP permission: KMS refuses", [DenyDetail.KmsDenied], KmsCodeViaS3), true));
        }

        var gpExportKey = c.NewKey("RV-25.1-gp-export");
        parts.Add(await NegativeWithUnchangedCount(c, exportControl, Exp, gpExportKey,
            async () => (await c.As(Gp).PutAsync(new PutRequest(c.Bucket(Exp), gpExportKey, body, Payloads.Sha256Base64(body), c.KeyArn("K-EXP")), ct)).Response,
            DenyAttributed("gp cannot GenerateDataKey with K-EXP", [DenyDetail.KmsDenied], KmsCodeViaS3), ct));
        parts.Add(CaseEvaluator.EvaluateNegative(parts[1], (await c.As(KpNoDecrypt).GetVersionAsync(c.Bucket(Stg), key, version, ct)).Response,
            DenyAttributed("kp-nodecrypt has S3 read but no key permission", [DenyDetail.KmsDenied], KmsCodeViaS3), true));

        // del uses no key: deleting a version needs no KMS permission.
        var (delSeed, delVersion) = await c.SeedAsync(Upl, Stg, c.NewKey("RV-25.1-del"), body, ct);
        parts.Add(delSeed);
        if (delVersion is not null)
        {
            var delKey = c.NewKey("RV-25.1-del2");
            var (_, v2) = await c.SeedAsync(Upl, Stg, delKey, body, ct);
            if (v2 is not null)
            {
                parts.Add(CaseEvaluator.EvaluatePositive(await c.As(Del).DeleteVersionAsync(c.Bucket(Stg), delKey, v2, ct), true));
            }
        }

        return CaseEvaluator.Combine(parts);
    }

    // ------------------------------------------------------------------ RV-07.1
    // Role × operation matrix for upl, sv, pe, dl, del and api (runbook §4.1). Every allowed row must succeed;
    // every other row must be refused with AccessDenied and leave no side effect. Each refused row is paired with
    // the same operation by a role that is allowed it (or gp/obs where no runtime role is), so the refusal is
    // attributable to the identity. Pinned objects are re-read after the matrix and must be byte-identical (E-int).
    private sealed record MatrixFixture(
        string StgKey, string StgVersion, string TaggedKey, string TaggedVersion, string CleanKey, string CleanVersion, string ExportKey, string ExportVersion, byte[] Body);

    private sealed record MatrixOperation(
        string Name, IReadOnlySet<RoleAlias> Allowed, RoleAlias ControlRole, bool Mutating,
        Func<CaseContext, IS3Port, MatrixFixture, CancellationToken, Task<(ProviderResponse Response, string Bucket, string CountKey)>> Run);

    private static readonly RoleAlias[] MatrixRoles = [Upl, Sv, Pe, Dl, Del, Api];

    private static IReadOnlyList<MatrixOperation> MatrixOperations { get; } =
    [
        new("PutObject staging ws/", new HashSet<RoleAlias> { Upl, Api }, Upl, true, async (c, p, f, ct) =>
        {
            var key = c.NewKey("RV-07.1-put");
            return ((await p.PutAsync(new PutRequest(c.Bucket(Stg), key, f.Body, Payloads.Sha256Base64(f.Body)), ct)).Response, Stg, key);
        }),
        new("PutObject export", new HashSet<RoleAlias> { Pe }, Pe, true, async (c, p, f, ct) =>
        {
            var key = c.NewKey("RV-07.1-exp");
            return ((await p.PutAsync(new PutRequest(c.Bucket(Exp), key, f.Body, Payloads.Sha256Base64(f.Body), c.KeyArn("K-EXP")), ct)).Response, Exp, key);
        }),
        new("GetObjectVersion staging (untagged)", new HashSet<RoleAlias> { Sv }, Sv, false, async (c, p, f, ct) =>
            ((await p.GetVersionAsync(c.Bucket(Stg), f.StgKey, f.StgVersion, ct)).Response, Stg, f.StgKey)),
        new("GetObjectVersion staging (tagged clean)", new HashSet<RoleAlias> { Sv, Pe }, Sv, false, async (c, p, f, ct) =>
            ((await p.GetVersionAsync(c.Bucket(Stg), f.TaggedKey, f.TaggedVersion, ct)).Response, Stg, f.TaggedKey)),
        new("GetObjectVersion clean", new HashSet<RoleAlias> { Pe, Dl, Api }, Dl, false, async (c, p, f, ct) =>
            ((await p.GetVersionAsync(c.Bucket(Cln), f.CleanKey, f.CleanVersion, ct)).Response, Cln, f.CleanKey)),
        new("GetObjectVersion export", new HashSet<RoleAlias> { Pe }, Pe, false, async (c, p, f, ct) =>
            ((await p.GetVersionAsync(c.Bucket(Exp), f.ExportKey, f.ExportVersion, ct)).Response, Exp, f.ExportKey)),
        new("GetObject latest staging", new HashSet<RoleAlias>(), Gp, false, async (c, p, f, ct) =>
            ((await p.GetLatestAsync(c.Bucket(Stg), f.StgKey, ct)).Response, Stg, f.StgKey)),
        new("GetObject latest clean", new HashSet<RoleAlias>(), Gp, false, async (c, p, f, ct) =>
            ((await p.GetLatestAsync(c.Bucket(Cln), f.CleanKey, ct)).Response, Cln, f.CleanKey)),
        new("DeleteObjectVersion staging", new HashSet<RoleAlias> { Del }, Del, true, async (c, p, f, ct) =>
        {
            var key = c.NewKey("RV-07.1-delv");
            var (_, version) = await c.SeedAsync(Upl, Stg, key, f.Body, ct);
            return version is null ? (ProviderResponse.NotAttempted, Stg, key) : (await p.DeleteVersionAsync(c.Bucket(Stg), key, version, ct), Stg, key);
        }),
        new("DeleteObject latest staging (delete marker)", new HashSet<RoleAlias>(), Gp, true, async (c, p, f, ct) =>
        {
            var key = c.NewKey("RV-07.1-marker");
            var (_, version) = await c.SeedAsync(Upl, Stg, key, f.Body, ct);
            return version is null ? (ProviderResponse.NotAttempted, Stg, key) : (await p.DeleteLatestAsync(c.Bucket(Stg), key, ct), Stg, key);
        }),
        new("ListBucket staging", new HashSet<RoleAlias>(), Obs, false, async (c, p, f, ct) =>
            (await p.ListObjectsAsync(c.Bucket(Stg), $"ws/{c.RunId}/", ct), Stg, f.StgKey)),
        new("ListBucketVersions staging", new HashSet<RoleAlias>(), Obs, false, async (c, p, f, ct) =>
            ((await p.CountVersionsAsync(c.Bucket(Stg), f.StgKey, ct)).Response, Stg, f.StgKey)),
        new("PutObjectVersionTagging staging (identical tags)", new HashSet<RoleAlias> { Sv }, Sv, false, async (c, p, f, ct) =>
            (await p.PutVersionTagsAsync(c.Bucket(Stg), f.TaggedKey, f.TaggedVersion, CleanTags("proof-RV-07.1-tagged"), ct), Stg, f.TaggedKey)),
        new("GetObjectVersionTagging staging", new HashSet<RoleAlias> { Sv, Pe }, Sv, false, async (c, p, f, ct) =>
            ((await p.GetVersionTagsAsync(c.Bucket(Stg), f.TaggedKey, f.TaggedVersion, ct)).Response, Stg, f.TaggedKey)),
        new("DeleteObjectVersionTagging staging (fresh object)", new HashSet<RoleAlias> { Sv }, Sv, false, async (c, p, f, ct) =>
        {
            var (_, version, key) = await SeedTaggedAsync(c, "RV-07.1-untag", tag: true, ct);
            return version is null ? (ProviderResponse.NotAttempted, Stg, key) : (await p.DeleteVersionTagsAsync(c.Bucket(Stg), key, version, ct), Stg, key);
        }),
        new("CopyObject tagged staging → clean", new HashSet<RoleAlias> { Pe }, Pe, true, async (c, p, f, ct) =>
        {
            var destination = c.NewKey("RV-07.1-copy");
            return ((await p.CopyVersionAsync(c.Bucket(Stg), f.TaggedKey, f.TaggedVersion, c.Bucket(Cln), destination, ct)).Response, Cln, destination);
        }),
    ];

    private static async Task<CaseOutcome> Rv07_1(CaseContext c, CancellationToken ct)
    {
        var body = Payloads.Synthetic(256, 701);
        var stgKey = c.NewKey("RV-07.1-stg");
        var (stgSeed, stgVersion) = await c.SeedAsync(Upl, Stg, stgKey, body, ct);
        var (tagged, taggedVersion, taggedKey) = await SeedTaggedAsync(c, "RV-07.1-tagged", tag: true, ct);
        var (clean, cleanVersion, cleanKey) = await SeedCleanAsync(c, "RV-07.1", ct);
        var exportKey = c.NewKey("RV-07.1-export");
        var export = await c.As(Pe).PutAsync(new PutRequest(c.Bucket(Exp), exportKey, body, Payloads.Sha256Base64(body), c.KeyArn("K-EXP")), ct);
        if (stgVersion is null || taggedVersion is null || cleanVersion is null || !Payloads.IsConcreteVersion(export.VersionId))
        {
            return CaseEvaluator.Combine([stgSeed, tagged, clean, CaseEvaluator.EvaluatePositive(export.Response, Payloads.IsConcreteVersion(export.VersionId))]);
        }

        var fixture = new MatrixFixture(stgKey, stgVersion, taggedKey, taggedVersion, cleanKey, cleanVersion, exportKey, export.VersionId!, body);
        var parts = new List<CaseOutcome>();
        foreach (var op in MatrixOperations)
        {
            var (controlResponse, _, _) = await op.Run(c, c.As(op.ControlRole), fixture, ct);
            var control = CaseEvaluator.EvaluatePositive(controlResponse, true) with { Reason = $"control {op.Name} by {RoleAliases.Name(op.ControlRole)}" };
            parts.Add(control);
            foreach (var role in MatrixRoles.Where(r => r != op.ControlRole))
            {
                if (op.Allowed.Contains(role))
                {
                    var (allowed, _, _) = await op.Run(c, c.As(role), fixture, ct);
                    parts.Add(CaseEvaluator.EvaluatePositive(allowed, true) with { Reason = $"{op.Name} allowed for {RoleAliases.Name(role)}" });
                    continue;
                }

                var expectation = Deny($"{op.Name} is not granted to {RoleAliases.Name(role)}", AccessDenied);
                if (op.Mutating)
                {
                    // Mutating rows target fresh keys; verify nothing was stored or removed there.
                    var outcome = await RunCountedAsync(c, op, c.As(role), fixture, control, expectation, ct);
                    parts.Add(outcome with { Reason = $"{op.Name} by {RoleAliases.Name(role)}: {outcome.Reason}" });
                }
                else
                {
                    var (refused, _, _) = await op.Run(c, c.As(role), fixture, ct);
                    var outcome = CaseEvaluator.EvaluateNegative(control, refused, expectation, true);
                    parts.Add(outcome with { Reason = $"{op.Name} by {RoleAliases.Name(role)}: {outcome.Reason}" });
                }
            }
        }

        // E-int: the pinned objects are unchanged after the whole matrix.
        var pinnedStg = await c.As(Sv).GetVersionAsync(c.Bucket(Stg), stgKey, stgVersion, ct);
        var pinnedClean = await c.As(Dl).GetVersionAsync(c.Bucket(Cln), cleanKey, cleanVersion, ct);
        parts.Add(CaseEvaluator.EvaluatePositive(pinnedStg.Response, pinnedStg.Body?.AsSpan().SequenceEqual(body) == true) with { Reason = "pinned staging object unchanged" });
        parts.Add(CaseEvaluator.EvaluatePositive(pinnedClean.Response, pinnedClean.Body is not null) with { Reason = "pinned clean object readable by version" });
        return CaseEvaluator.Combine(parts);
    }

    private static async Task<CaseOutcome> RunCountedAsync(
        CaseContext c, MatrixOperation op, IS3Port port, MatrixFixture fixture, CaseOutcome control, DenialExpectation expectation, CancellationToken ct)
    {
        // Each mutating operation uses a fresh key, so the key's version count after the refusal is exact: 0 for a
        // refused PUT or copy, 1 (the seeded version) for a refused delete. Delete markers are not counted as
        // versions; a refused DeleteObject is attributed by its code and paired control only.
        var (response, countBucket, countKey) = await op.Run(c, port, fixture, ct);
        var keyCount = await c.CountVersionsAsync(countBucket, countKey, ct);
        var outcome = CaseEvaluator.EvaluateNegative(control, response, expectation, true);
        if (outcome.Status != CaseStatus.Passed)
        {
            return outcome;
        }

        // A refused PUT/copy leaves the fresh key empty; a refused delete leaves the seeded version (1) in place.
        var expectedAtKey = op.Name.StartsWith("Delete", StringComparison.Ordinal) ? 1 : 0;
        if (keyCount is null)
        {
            return CaseEvaluator.SideEffectUnavailable("version count");
        }

        return keyCount == expectedAtKey ? outcome : new CaseOutcome(CaseStatus.Failed, "a refused operation left a storage side effect");
    }

    // ------------------------------------------------------------------ RV-07.3
    // Runtime roles cannot reconfigure the run buckets. The observer reads each configuration; each runtime role
    // then attempts to write it back UNCHANGED (no-op-equivalent), so even an unexpectedly permitted write cannot
    // change anything; E-cfg before and after must be identical. Under BucketOwnerEnforced an ACL write may be
    // 400 AccessControlListNotSupported: recorded as rejected, not as allowed.
    // PARTIAL: the separate H4 simulation without the boundary (SIMULATED_POLICY_EVALUATION) needs the diagnostics
    // permission set and is not part of this harness.
    private static readonly BucketConfigKind[] WritableKinds =
    [
        BucketConfigKind.Versioning, BucketConfigKind.Policy, BucketConfigKind.Lifecycle, BucketConfigKind.Cors,
        BucketConfigKind.Encryption, BucketConfigKind.PublicAccessBlock, BucketConfigKind.OwnershipControls, BucketConfigKind.Acl,
    ];

    private static readonly BucketConfigKind[] HashedKinds =
    [
        BucketConfigKind.Versioning, BucketConfigKind.Policy, BucketConfigKind.Lifecycle, BucketConfigKind.Cors,
        BucketConfigKind.Encryption, BucketConfigKind.PublicAccessBlock, BucketConfigKind.OwnershipControls,
    ];

    private static async Task<CaseOutcome> Rv07_3(CaseContext c, CancellationToken ct)
    {
        var parts = new List<CaseOutcome>();
        foreach (var bucket in new[] { Stg, Cln, Exp })
        {
            var name = c.Bucket(bucket);
            var snapshots = new Dictionary<BucketConfigKind, BucketConfigSnapshot>();
            var reads = new List<CaseOutcome>();
            foreach (var kind in WritableKinds)
            {
                var (response, snapshot) = await c.As(Obs).ReadConfigSnapshotAsync(name, kind, ct);
                reads.Add(CaseEvaluator.EvaluatePositive(response, snapshot is not null));
                if (snapshot is not null)
                {
                    snapshots[kind] = snapshot;
                }
            }

            var control = CaseEvaluator.Combine(reads) with { Reason = $"observer reads every {bucket} configuration" };
            parts.Add(control);
            var before = await HashConfigurationAsync(c, name, ct);
            foreach (var role in new[] { Upl, UplAlt, Sv, SvDisc, Pe, Dl, Api, Del })
            {
                foreach (var (kind, snapshot) in snapshots)
                {
                    if (!snapshot.Present && kind is not (BucketConfigKind.Cors or BucketConfigKind.Acl))
                    {
                        continue; // an absent configuration is never written (no equivalent no-op exists)
                    }

                    var refused = await c.As(role).WriteEquivalentConfigAsync(name, snapshot, ct);
                    var expectation = kind == BucketConfigKind.Acl
                        ? Deny("ACL writes are refused (AccessDenied, or 400 under BucketOwnerEnforced)", AccessDenied, (400, ErrorCodes.AccessControlListNotSupported))
                        : Deny("runtime roles hold no bucket-configuration permission", AccessDenied);
                    var outcome = CaseEvaluator.EvaluateNegative(control, refused, expectation, true);
                    parts.Add(outcome with { Reason = $"{bucket} {kind} by {RoleAliases.Name(role)}: {outcome.Reason}" });
                }
            }

            var after = await HashConfigurationAsync(c, name, ct);
            parts.Add(before is null || after is null
                ? CaseEvaluator.SideEffectUnavailable($"{bucket} configuration")
                : before == after ? new CaseOutcome(CaseStatus.Passed, $"{bucket} configuration unchanged (E-cfg before/after)") : new CaseOutcome(CaseStatus.Failed, $"{bucket} configuration changed"));
        }

        // Supplementary H4 simulation without the boundary (operator evidence, SIMULATED_POLICY_EVALUATION; recorded
        // separately; never counted as a provider denial).
        parts.Add(Execution.OperatorEvidenceValidator.Summarize("RV-07.3", c.OperatorEvidence, c.Manifest));
        return CaseEvaluator.Combine(parts);
    }

    private static async Task<string?> HashConfigurationAsync(CaseContext c, string bucket, CancellationToken ct)
    {
        var all = new List<string>();
        foreach (var kind in HashedKinds)
        {
            var config = await c.As(Obs).GetBucketConfigAsync(bucket, kind, ct);
            if (config.Response.Kind != ResponseKind.Success)
            {
                return null;
            }

            all.Add($"{kind}={config.CanonicalJson ?? "none"}");
        }

        return Payloads.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", all)));
    }

    // ------------------------------------------------------------------ RV-08
    // Prefix-scoped credentials stay in their prefix. gp is narrowed by a session policy to ws/<RUN_ID>/rv-08/a/.
    // Positive: write and read inside A. Negatives: write to B, read B by version, path-traversal key spellings,
    // and an A grant altered to name a B key. The invariant is checked on storage: nothing is ever written under B.
    // Prefixes are NOT tenant authorization (WS-07, R5): this proves only S3 prefix confinement.
    private static async Task<CaseOutcome> Rv08(CaseContext c, CancellationToken ct)
    {
        var a = $"ws/{c.RunId}/rv-08/a/";
        var b = $"ws/{c.RunId}/rv-08/b/";
        var stg = c.Bucket(Stg);
        var keyArn = c.KeyArn("K-STG");
        var body = Payloads.Synthetic(128, 801);
        var sha = Payloads.Sha256Base64(body);
        var narrowed = await c.NarrowedAsync(Gp, SessionPolicy(["s3:PutObject", "s3:GetObjectVersion"], [$"arn:aws:s3:::{stg}/{a}*"], ["kms:GenerateDataKey", "kms:Decrypt"], keyArn), ct);

        var (bSeed, bVersion) = await c.SeedAsync(Upl, Stg, b + "seed", body, ct);
        if (bVersion is null)
        {
            return bSeed;
        }

        var aKey = a + Guid.NewGuid().ToString("N");
        var put = await narrowed.PutAsync(new PutRequest(stg, aKey, body, sha), ct);
        var read = put.VersionId is { } aVersion ? await narrowed.GetVersionAsync(stg, aKey, aVersion, ct) : null;
        var control = CaseEvaluator.Combine(
        [
            CaseEvaluator.EvaluatePositive(put.Response, Payloads.IsConcreteVersion(put.VersionId)),
            read is null ? CaseOutcome.NotTested("no A version") : CaseEvaluator.EvaluatePositive(read.Response, read.Body?.AsSpan().SequenceEqual(body) == true),
        ]);
        var deny = Deny("outside the session-policy prefix: implicitly denied", AccessDenied);
        var bBefore = await c.CountVersionsAsync(Stg, b, ct);
        var parts = new List<CaseOutcome>
        {
            control,
            await NegativeWithUnchangedCount(c, control, Stg, b, async () => (await narrowed.PutAsync(new PutRequest(stg, b + Guid.NewGuid().ToString("N"), body, sha), ct)).Response, deny, ct),
            CaseEvaluator.EvaluateNegative(control, (await narrowed.GetVersionAsync(stg, b + "seed", bVersion, ct)).Response, deny, true),
        };

        // Traversal spellings: S3 keys are literal; a client that normalized them would be refused by the policy.
        // Either way nothing may appear under B.
        foreach (var traversal in new[] { "../b/t1", "%2e%2e/b/t2", "..%2Fb/t3", "./../b/t4" })
        {
            var response = (await narrowed.PutAsync(new PutRequest(stg, a + traversal, body, sha), ct)).Response;
            parts.Add(RemoteErrorClassifier.IsInfrastructure(response) || response.Kind == ResponseKind.NotAttempted
                ? new CaseOutcome(CaseStatus.Inconclusive, $"traversal spelling not observed ({response.Kind})")
                : new CaseOutcome(CaseStatus.Passed, $"traversal spelling {(response.Kind == ResponseKind.Success ? "stored literally inside A" : "refused")}", response.HttpStatus, response.ErrorCode));
        }

        var grantKey = a + Guid.NewGuid().ToString("N");
        var grant = narrowed.PresignBoundPut(stg, grantKey, body.LongLength, sha, TimeSpan.FromMinutes(5));
        var altered = new GrantRequest(GrantMutation.SwapKey, b + Guid.NewGuid().ToString("N"), null, body, BodyMode.ContentLength,
            new Dictionary<string, string> { ["x-amz-checksum-sha256"] = sha });
        parts.Add(CaseEvaluator.EvaluateNegative(control, (await narrowed.SendGrantAsync(grant, altered, ct)).Response, Deny("an altered grant fails SigV4", SignatureMismatch), true));

        var bAfter = await c.CountVersionsAsync(Stg, b, ct);
        parts.Add(bBefore is null || bAfter is null
            ? CaseEvaluator.SideEffectUnavailable("B prefix version count")
            : bAfter == bBefore ? new CaseOutcome(CaseStatus.Passed, "nothing was written under B") : new CaseOutcome(CaseStatus.Failed, "a version appeared under B"));
        return CaseEvaluator.Combine(parts) is var combined && combined.Status == CaseStatus.Passed
            ? combined with { Reason = "prefix confinement held (S3 prefixes are not tenant authorization: R5)" }
            : combined;
    }
}
