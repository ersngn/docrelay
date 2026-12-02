using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Execution;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Results;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>Synthetic environment: no real environment variable is read by offline tests.</summary>
public sealed class FakeEnvironment(Dictionary<string, string>? values = null) : IEnvironmentSource
{
    public Dictionary<string, string> Values { get; } = values ?? [];

    public List<string> Reads { get; } = [];

    public string? Get(string name)
    {
        Reads.Add(name);
        return Values.GetValueOrDefault(name);
    }

    public IEnumerable<string> Names() => Values.Keys.ToList();
}

public sealed class FakeFiles : IFileSource
{
    public Dictionary<string, string> Content { get; } = [];

    public int ReadCount { get; private set; }

    public bool Exists(string path) => Content.ContainsKey(path);

    public string ReadAllText(string path)
    {
        ReadCount++;
        return Content[path];
    }
}

public sealed class FakeClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = now;

    public void Advance(TimeSpan by) => UtcNow += by;
}

/// <summary>A fully synthetic, valid opt-in (fake account 000000000000; no real identifiers).</summary>
public static class Synthetic
{
    public const string RunId = "d01-20270115-ab12";
    public const string Account = "000000000000";
    public const string Profile = "docrelay-sandbox-runner";
    public const string ConfigPath = "/operator/run-config.json";
    public const string ManifestPath = "/operator/manifest.json";
    public const string OperatorEvidencePath = "/operator/operator-evidence.json";
    public static readonly DateTimeOffset Now = new(2027, 1, 15, 10, 0, 0, TimeSpan.Zero);
    /// <summary>The synthetic configuration document every hashed bucket configuration is reviewed against.</summary>
    public const string ConfigDocument = "{\"synthetic\":true}";

    private static readonly string H = CanonicalJson.Sha256Hex(ConfigDocument);

    /// <summary>A structurally valid characterization scope (RV-02.1 depends on RV-01, the first decisive case).</summary>
    public static IReadOnlyList<string> Scope { get; } = ["RV-01", "RV-02.1"];

    public static RemoteRunConfiguration Config(Func<RemoteRunConfiguration, RemoteRunConfiguration>? edit = null)
    {
        var config = new RemoteRunConfiguration(RunConfigurationValidator.SupportedSchemaVersion, RunId, Account, Profile, HarnessConstants.Region, HarnessConstants.Phase,
            "OWNER-AUTH-EXAMPLE-001", ManifestPath, Scope, RunLimits.ApprovedPhase1Maxima, RunKinds.Characterization, [], "/operator/runs/d01-20270115-ab12", OperatorEvidencePath);
        return edit is null ? config : edit(config);
    }

    public static Dictionary<string, string> Tags() => new(StringComparer.Ordinal)
    {
        [HarnessConstants.RunIdTagKey] = RunId,
        [HarnessConstants.PurposeTagKey] = HarnessConstants.PurposeTagValue,
    };

    public static ResourceManifest Manifest(Func<ResourceManifest, ResourceManifest>? edit = null)
    {
        ManifestBucket Bucket(string logical, string key, bool cors) =>
            new(logical, $"drtest-{RunId}-{logical.ToLowerInvariant()}-0a1b2c", key, Tags(), new BucketConfigurationHashes(H, cors ? H : null, H, H, H, H));
        ManifestKey Key(string logical, int n) =>
            new(logical, $"arn:aws:kms:eu-central-1:{Account}:key/00000000-0000-4000-8000-00000000000{n}", Tags(), H);
        var manifest = new ResourceManifest(1, RunId, Account, HarnessConstants.Region, HarnessConstants.Phase, "OWNER-AUTH-EXAMPLE-001",
            [.. Scope, "RV-24a"],
            new ManifestWindow(Now.AddHours(-1), Now.AddHours(20)),
            Now.AddHours(-2),
            new GovernanceRecord("ACTIVE", 0, true, Now.AddMinutes(-90)),
            [Bucket("STG", "K-STG", true), Bucket("CLN", "K-CLN", false), Bucket("EXP", "K-EXP", false)],
            [Key("K-STG", 1), Key("K-CLN", 2), Key("K-EXP", 3), Key("K-DEC", 4)],
            RoleAliases.All.Select(r => new ManifestRole(RoleAliases.Name(r), $"arn:aws:iam::{Account}:role/drtest/{RoleAliases.RoleName(r)}",
                HarnessConstants.BoundaryPolicyName, H, [H], [])).ToList(),
            RunLimits.ApprovedPhase1Maxima);
        return edit is null ? manifest : edit(manifest);
    }

    public static string Json<T>(T value) => JsonSerializer.Serialize(value, StrictJson.Options);

    /// <summary>Synthetic adapter environment: the in-memory control plane and synthetic static credentials, so an
    /// offline run never reads real AWS profiles or caches and never reaches the network.</summary>
    public static AdapterEnvironment Adapters(SyntheticControlPlane aws) =>
        new(aws.Transport, (_, _) => new OperatorCredentialResult(new Amazon.Runtime.BasicAWSCredentials("SYNTHETICKEYID", "synthetic-secret"), "synthetic"), OperatorCredentialsControlled: true);

    /// <summary>Valid, human-reviewed synthetic operator evidence bound to <paramref name="manifest"/> (RV-01 public-policy
    /// attempts for every bucket; RV-07.3 simulations for every runtime role).</summary>
    public static OperatorEvidenceDocument OperatorEvidence(ResourceManifest manifest, Func<OperatorEvidenceDocument, OperatorEvidenceDocument>? edit = null)
    {
        var hash = CanonicalJson.Sha256Hex(Json(manifest));
        var doc = new OperatorEvidenceDocument(1, RunId, hash, "OWNER-AUTH-EXAMPLE-001",
            new OperatorEvidenceReview("owner", Now.AddMinutes(-10), "OWNER-REVIEW-EXAMPLE-001", true),
            manifest.Buckets.Select(b => new PublicPolicyAttempt(b.LogicalName, Now.AddMinutes(-40), OperatorEvidenceValidator.BeforeAnyObject, 0, true, true,
                new ReviewedHashes(b.ConfigurationHashes.Policy, b.ConfigurationHashes.PublicAccessBlock),
                new ReviewedHashes(b.ConfigurationHashes.Policy, b.ConfigurationHashes.PublicAccessBlock),
                new SanitizedOutcome("put-reviewed-private-policy", 204, "none", "none"),
                new SanitizedOutcome("put-public-policy", 403, "AccessDenied", OperatorEvidenceValidator.BlockPublicPolicy))).ToList(),
            OperatorEvidenceValidator.RuntimeRoles.Select(r => new PolicySimulation(r, Now.AddMinutes(-30), true, OperatorEvidenceValidator.RequiredSimulatedActions, 0)).ToList());
        return edit is null ? doc : edit(doc);
    }

    /// <summary>A complete, valid opt-in environment plus files.</summary>
    public static (FakeEnvironment Env, FakeFiles Files) OptIn(RemoteRunConfiguration? config = null, ResourceManifest? manifest = null)
    {
        var env = new FakeEnvironment(new Dictionary<string, string>
        {
            [HarnessConstants.ModeVariable] = HarnessConstants.ModeValue,
            [HarnessConstants.RunConfigVariable] = ConfigPath,
            [HarnessConstants.InvocationVariable] = RunId,
        });
        var files = new FakeFiles();
        files.Content[ConfigPath] = Json(config ?? Config());
        var m = manifest ?? Manifest();
        files.Content[ManifestPath] = Json(m);
        files.Content[OperatorEvidencePath] = Json(OperatorEvidence(m));
        return (env, files);
    }
}

/// <summary>
/// An in-memory, network-free stand-in for S3 used ONLY to exercise harness logic. It models a small subset of
/// semantics (versions, a permission table, bound-PUT signature/length/checksum checks). Results against it are
/// recorded as OfflineFakeOnly and are never provider evidence.
/// </summary>
public sealed class FakeS3World
{
    private readonly Dictionary<(string Bucket, string Key), List<(string Version, byte[] Body, string Sha)>> _objects = [];
    private int _versions;

    public Func<RoleAlias, string, string, bool> Allow { get; set; } = (_, _, _) => true;

    /// <summary>Simulates a VULNERABLE provider that ignores the signed Content-Length (for stop-rule tests).</summary>
    public bool IgnoreSignedLength { get; set; }

    public List<string> Requests { get; } = [];

    internal Dictionary<(string Bucket, string Key), long> PresignedLengths { get; } = [];

    public IS3Port Port(RoleAlias role) => new FakeS3Port(this, role);

    internal string NewVersion() => $"v{Interlocked.Increment(ref _versions):D6}fakeversion";

    internal List<(string Version, byte[] Body, string Sha)> Versions(string bucket, string key)
    {
        if (!_objects.TryGetValue((bucket, key), out var list))
        {
            list = [];
            _objects[(bucket, key)] = list;
        }

        return list;
    }

    internal int Count(string bucket, string prefix) =>
        _objects.Where(o => o.Key.Bucket == bucket && o.Key.Key.StartsWith(prefix, StringComparison.Ordinal)).Sum(o => o.Value.Count);
}

internal sealed class FakeS3Port(FakeS3World world, RoleAlias role) : IS3Port
{
    private static readonly ProviderResponse Denied = ProviderResponse.Error(403, ErrorCodes.AccessDenied, DenyDetail.NoIdentityPolicyAllows);

    public RoleAlias Identity => role;

    private bool Allowed(string op, string bucket)
    {
        world.Requests.Add($"{RoleAliases.Name(role)}:{op}:{bucket}");
        return world.Allow(role, op, bucket);
    }

    public Task<PutResult> PutAsync(PutRequest request, CancellationToken ct)
    {
        if (!Allowed("PutObject", request.Bucket))
        {
            return Task.FromResult(new PutResult(Denied, null));
        }

        if (request.ChecksumSha256Base64 is not null && request.ChecksumSha256Base64 != Contracts.Payloads.Sha256Base64(request.Body))
        {
            return Task.FromResult(new PutResult(ProviderResponse.Error(400, ErrorCodes.BadDigest), null));
        }

        return Task.FromResult(new PutResult(ProviderResponse.Ok(), Store(request.Bucket, request.Key, request.Body)));
    }

    private string Store(string bucket, string key, byte[] body)
    {
        var version = world.NewVersion();
        world.Versions(bucket, key).Add((version, body, Contracts.Payloads.Sha256Base64(body)));
        return version;
    }

    public Task<ReadResult> GetVersionAsync(string bucket, string key, string versionId, CancellationToken ct)
    {
        if (!Allowed("GetObjectVersion", bucket))
        {
            return Task.FromResult(new ReadResult(Denied, null, null));
        }

        var found = world.Versions(bucket, key).FirstOrDefault(v => v.Version == versionId);
        return Task.FromResult(found.Version is null
            ? new ReadResult(ProviderResponse.Error(404, ErrorCodes.NoSuchVersion), null, null)
            : new ReadResult(ProviderResponse.Ok(), found.Body, found.Version));
    }

    public Task<ReadResult> GetLatestAsync(string bucket, string key, CancellationToken ct)
    {
        if (!Allowed("GetObject", bucket))
        {
            return Task.FromResult(new ReadResult(Denied, null, null));
        }

        var list = world.Versions(bucket, key);
        return Task.FromResult(list.Count == 0
            ? new ReadResult(ProviderResponse.Error(404, ErrorCodes.NoSuchKey), null, null)
            : new ReadResult(ProviderResponse.Ok(), list[^1].Body, list[^1].Version));
    }

    public Task<HeadResult> HeadAsync(string bucket, string key, string? versionId, bool checksumMode, CancellationToken ct)
    {
        if (!Allowed(versionId is null ? "GetObject" : "GetObjectVersion", bucket))
        {
            return Task.FromResult(new HeadResult(ProviderResponse.Error(403, ErrorCodes.NoErrorBody), null, null, null, false, null, null, null));
        }

        var list = world.Versions(bucket, key);
        var found = versionId is null ? list.LastOrDefault() : list.FirstOrDefault(v => v.Version == versionId);
        return Task.FromResult(found.Version is null
            ? new HeadResult(ProviderResponse.Error(404, ErrorCodes.NoErrorBody), null, null, null, false, null, null, null)
            : new HeadResult(ProviderResponse.Ok(), found.Body.LongLength, checksumMode ? found.Sha : null, found.Version, false, null, true, "\"etag\""));
    }

    public Task<AttributesResult> GetObjectAttributesAsync(string bucket, string key, string versionId, CancellationToken ct)
    {
        if (!Allowed("GetObjectVersionAttributes", bucket))
        {
            return Task.FromResult(new AttributesResult(Denied, null, null));
        }

        var match = world.Versions(bucket, key).FirstOrDefault(v => v.Version == versionId);
        return Task.FromResult(match.Body is null
            ? new AttributesResult(ProviderResponse.Error(404, ErrorCodes.NoSuchVersion), null, null)
            : new AttributesResult(ProviderResponse.Ok(), match.Sha, match.Body.LongLength));
    }

    public Task<(ProviderResponse Response, BucketConfigSnapshot? Snapshot)> ReadConfigSnapshotAsync(string bucket, BucketConfigKind kind, CancellationToken ct) =>
        Task.FromResult(Allowed("GetBucketConfiguration", bucket)
            ? (ProviderResponse.Ok(), (BucketConfigSnapshot?)BucketConfigSnapshot.ForTests(kind, kind == BucketConfigKind.Cors ? null : $"{kind}"))
            : (Denied, (BucketConfigSnapshot?)null));

    public Task<ProviderResponse> WriteEquivalentConfigAsync(string bucket, BucketConfigSnapshot snapshot, CancellationToken ct) =>
        Task.FromResult(Allowed($"PutBucketConfiguration:{snapshot.Kind}", bucket) ? ProviderResponse.Ok() : Denied);

    /// <summary>The fake never creates multipart uploads; the count is always 0 when the observer may list.</summary>
    public Task<CountResult> CountMultipartUploadsAsync(string bucket, string keyPrefix, CancellationToken ct) =>
        Task.FromResult(Allowed("ListBucketMultipartUploads", bucket) ? new CountResult(ProviderResponse.Ok(), 0) : new CountResult(ProviderResponse.Error(403, ErrorCodes.AccessDenied), null));

    public IReadOnlyList<string> SignedHeaderNamesWhenSupported(string bucket, string key, long contentLength, string checksumSha256Base64) =>
        ["content-length", "host", "x-amz-checksum-sha256", "x-amz-sdk-checksum-algorithm"];

    public Task<CountResult> CountVersionsAsync(string bucket, string keyPrefix, CancellationToken ct) =>
        Task.FromResult(Allowed("ListBucketVersions", bucket)
            ? new CountResult(ProviderResponse.Ok(), world.Count(bucket, keyPrefix))
            : new CountResult(Denied, null));

    public Task<ProviderResponse> ListObjectsAsync(string bucket, string prefix, CancellationToken ct) =>
        Task.FromResult(Allowed("ListBucket", bucket) ? ProviderResponse.Ok() : Denied);

    public Task<(ProviderResponse Response, IReadOnlyList<string>? Names)> ListBucketsAsync(string namePrefix, CancellationToken ct) =>
        Task.FromResult(Allowed("ListAllMyBuckets", "*")
            ? (ProviderResponse.Ok(), (IReadOnlyList<string>?)new List<string> { namePrefix + "stg" })
            : (Denied, (IReadOnlyList<string>?)null));

    public Task<ProviderResponse> DeleteVersionAsync(string bucket, string key, string versionId, CancellationToken ct)
    {
        if (!Allowed("DeleteObjectVersion", bucket))
        {
            return Task.FromResult(Denied);
        }

        world.Versions(bucket, key).RemoveAll(v => v.Version == versionId);
        return Task.FromResult(ProviderResponse.Ok(204));
    }

    public Task<ProviderResponse> DeleteLatestAsync(string bucket, string key, CancellationToken ct) =>
        Task.FromResult(Allowed("DeleteObject", bucket) ? ProviderResponse.Ok(204) : Denied);

    public Task<ProviderResponse> PutVersionTagsAsync(string bucket, string key, string versionId, IReadOnlyDictionary<string, string> tags, CancellationToken ct) =>
        throw new NotSupportedException("not modelled by the fake");

    public Task<TagResult> GetVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct) =>
        throw new NotSupportedException("not modelled by the fake");

    public Task<ProviderResponse> DeleteVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct) =>
        throw new NotSupportedException("not modelled by the fake");

    public Task<PutResult> CopyVersionAsync(string sourceBucket, string sourceKey, string sourceVersionId, string destinationBucket, string destinationKey, CancellationToken ct) =>
        throw new NotSupportedException("not modelled by the fake");

    public Task<ConfigResult> GetBucketConfigAsync(string bucket, BucketConfigKind kind, CancellationToken ct) =>
        throw new NotSupportedException("not modelled by the fake");

    public SensitiveGrant PresignBoundPut(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime)
    {
        var expires = DateTimeOffset.UtcNow.Add(lifetime);
        var signed = $"X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=FAKE{RoleAliases.Name(role)}%2F20270115%2Feu-central-1%2Fs3%2Faws4_request"
            + $"&X-Amz-Date=20270115T100000Z&X-Amz-Expires={(int)lifetime.TotalSeconds}&X-Amz-SignedHeaders=content-length%3Bhost%3Bx-amz-checksum-sha256";
        world.PresignedLengths[(bucket, key)] = contentLength;
        var signature = Sign(bucket, key, contentLength, checksumSha256Base64, signed);
        var url = new Uri($"https://{bucket}.s3.eu-central-1.amazonaws.com/{key}?{signed}&X-Amz-Signature={signature}");
        return new SensitiveGrant(url, "PUT", expires);
    }

    public SensitiveGrant PresignBoundPutForAgeBoundTest(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime) =>
        PresignBoundPut(bucket, key, contentLength, checksumSha256Base64, lifetime);

    public SensitiveGrant PresignVersionGetForAgeBoundTest(string bucket, string key, string versionId, TimeSpan lifetime) =>
        throw new NotSupportedException("not modelled by the fake");

    public SensitiveGrant PresignLatestGetForMarkerCheck(string bucket, string key, TimeSpan lifetime) =>
        throw new NotSupportedException("not modelled by the fake");

    public SensitiveGrant PresignVersionGet(string bucket, string key, string versionId, TimeSpan lifetime, string? contentDisposition, string? cacheControl) =>
        throw new NotSupportedException("not modelled by the fake");

    public Task<GrantResponse> SendGrantAsync(SensitiveGrant grant, GrantRequest request, CancellationToken ct)
    {
        var url = GrantTamper.Apply(grant.Url, request.Mutation, request.MutationValue, request.CredentialDonor?.Url);
        var bucket = url.Host.Split('.')[0];
        var key = Uri.UnescapeDataString(url.AbsolutePath.TrimStart('/'));
        world.Requests.Add($"{RoleAliases.Name(role)}:grant:{bucket}");
        if (request.BodyMode == BodyMode.Chunked)
        {
            return Result(ProviderResponse.Error(501, ErrorCodes.NotImplemented));
        }

        var query = url.Query.TrimStart('?');
        var signatureIndex = query.IndexOf("&X-Amz-Signature=", StringComparison.Ordinal);
        var signedPart = query[..signatureIndex];
        var presented = query[(signatureIndex + "&X-Amz-Signature=".Length)..];
        var body = request.Body ?? [];
        var checksum = request.ExtraHeaders?.GetValueOrDefault("x-amz-checksum-sha256");
        var method = request.MethodOverride?.Method ?? grant.Method;
        // A real provider signs the Content-Length actually sent; the VULNERABLE mode uses the presigned length
        // instead, i.e. it ignores a length mismatch (used to prove that the coordinator's stop rule fires).
        var lengthForSignature = world.IgnoreSignedLength && world.PresignedLengths.TryGetValue((bucket, key), out var presigned)
            ? presigned
            : body.LongLength;
        var expected = Sign(bucket, key, lengthForSignature, checksum ?? string.Empty, signedPart);
        if (method != "PUT" || checksum is null || !string.Equals(expected, presented, StringComparison.Ordinal)
            || request.ExtraHeaders!.Keys.Any(h => h.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase) && h != "x-amz-checksum-sha256"))
        {
            return Result(ProviderResponse.Error(403, ErrorCodes.SignatureDoesNotMatch));
        }

        if (checksum != Contracts.Payloads.Sha256Base64(body))
        {
            return Result(ProviderResponse.Error(400, ErrorCodes.BadDigest));
        }

        if (!world.Allow(role, "PutObject", bucket))
        {
            return Result(Denied);
        }

        var version = Store(bucket, key, body);
        return Task.FromResult(new GrantResponse(ProviderResponse.Ok(), 0, version, null, null, null));
    }

    private static Task<GrantResponse> Result(ProviderResponse r) => Task.FromResult(new GrantResponse(r, null, null, null, null, null));

    public Task<ProviderResponse> AnonymousAsync(HttpMethod method, string bucket, string? key, CancellationToken ct) =>
        Task.FromResult(Denied);

    private string Sign(string bucket, string key, long length, string checksum, string signedQuery)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{RoleAliases.Name(role)}|{bucket}|{key}|{length}|{checksum}|{signedQuery}")));
    }
}

/// <summary>In-memory run store for offline tests: same claim-once semantics as <see cref="FileRunStore"/>.</summary>
public sealed class InMemoryRunStore : IRunStore
{
    private readonly HashSet<string> _claimed = new(StringComparer.Ordinal);

    public List<string> Journal { get; } = [];

    public bool FailJournal { get; set; }

    public RunAttempt? TryClaim(string runId, string manifestSha256, DateTimeOffset now, out string reason)
    {
        lock (_claimed)
        {
            if (!_claimed.Add(runId) | !_claimed.Add("manifest:" + manifestSha256))
            {
                reason = "already claimed: no resume";
                return null;
            }
        }

        reason = "claimed";
        return new Attempt(this);
    }

    private sealed class Attempt(InMemoryRunStore store) : RunAttempt
    {
        public override void Reserved(long sequence, OperationCost cost, bool isStopProbe) => Add($"reserve:{sequence}:{cost.Class}:{isStopProbe}");

        public override void Adjusted(long sequence, string kind, long storedObjects, long storedBytes, long downloadRefund) => Add($"{kind}:{sequence}");

        public override void Stopped(string reason, int inFlightAtStop) => Add($"stop:{inFlightAtStop}");

        public override void Complete(BudgetSnapshot final) => Add("complete");

        public override void Dispose()
        {
        }

        private void Add(string line)
        {
            if (store.FailJournal)
            {
                throw new IOException("synthetic journal failure");
            }

            lock (store.Journal)
            {
                store.Journal.Add(line);
            }
        }
    }
}
