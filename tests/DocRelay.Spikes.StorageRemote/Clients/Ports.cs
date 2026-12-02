using DocRelay.Spikes.StorageRemote.Results;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>A presigned grant held in memory only. ToString never reveals the URL; it has no serializable
/// members. Grants are never logged, persisted or put into evidence (H-10).</summary>
public sealed class SensitiveGrant
{
    internal SensitiveGrant(Uri url, string method, DateTimeOffset expiresAt)
    {
        Url = url;
        Method = method;
        ExpiresAt = expiresAt;
    }

    internal Uri Url { get; }

    public string Method { get; }

    public DateTimeOffset ExpiresAt { get; }

    public override string ToString() => $"{Method} grant (URL withheld)";
}

public sealed record PutRequest(
    string Bucket,
    string Key,
    byte[] Body,
    string? ChecksumSha256Base64 = null,
    string? KmsKeyArn = null,
    bool IfNoneMatchAny = false);

public sealed record PutResult(ProviderResponse Response, string? VersionId, string? ChecksumSha256Base64 = null);

public sealed record ReadResult(ProviderResponse Response, byte[]? Body, string? VersionId);

public sealed record HeadResult(
    ProviderResponse Response,
    long? ContentLength,
    string? ChecksumSha256Base64,
    string? VersionId,
    bool DeleteMarker,
    string? EncryptionKeyArn,
    bool? BucketKeyEnabled,
    string? ETag);

public sealed record CountResult(ProviderResponse Response, int? Count);

public sealed record TagResult(ProviderResponse Response, IReadOnlyDictionary<string, string>? Tags);

/// <summary>Safe response facts of a raw grant request: only allowlisted header values are kept.</summary>
public sealed record GrantResponse(
    ProviderResponse Response,
    long? BodyLength,
    string? VersionIdHeader,
    string? ContentDisposition,
    string? CacheControl,
    string? ContentTypeOptions,
    bool? DeleteMarker = null);

public enum BodyMode
{
    /// <summary>A body with an exact Content-Length header.</summary>
    ContentLength,

    /// <summary>A body sent with Transfer-Encoding: chunked and no Content-Length.</summary>
    Chunked,
}

public enum BucketConfigKind
{
    Policy,
    Cors,
    Lifecycle,
    Encryption,
    Versioning,
    PublicAccessBlock,
    OwnershipControls,
    Tags,

    /// <summary>RV-07.3 write only: a canned <c>private</c> bucket ACL (no read; under BucketOwnerEnforced it is
    /// rejected with 400 AccessControlListNotSupported).</summary>
    Acl,
}

/// <summary>RV-26: exact-version object attributes.</summary>
public sealed record AttributesResult(ProviderResponse Response, string? ChecksumSha256Base64, long? Size);

/// <summary>
/// RV-07.3: an in-memory copy of one bucket configuration exactly as the provider returned it, read by the
/// observer. It is only ever written back UNCHANGED (a no-op-equivalent write), so a runtime role that is
/// unexpectedly allowed to write cannot change the configuration. It holds ARNs: never logged or persisted.
/// </summary>
public sealed class BucketConfigSnapshot
{
    internal BucketConfigSnapshot(BucketConfigKind kind, object? value)
    {
        Kind = kind;
        Value = value;
    }

    public BucketConfigKind Kind { get; }

    internal object? Value { get; }

    public bool Present => Value is not null;

    /// <summary>OFFLINE TESTS ONLY.</summary>
    internal static BucketConfigSnapshot ForTests(BucketConfigKind kind, object? value) => new(kind, value);

    public override string ToString() => $"configuration snapshot ({Kind}; content withheld)";
}

/// <summary>Configuration read through the observer: a harness-defined canonical JSON projection (see
/// README "configuration projections") or null when the provider reports no such configuration.</summary>
public sealed record ConfigResult(ProviderResponse Response, string? CanonicalJson);

/// <summary>
/// Role-scoped S3 operations used by contract cases. One instance per role session; it never falls back to
/// another identity. The only implementation that talks to AWS is <c>AwsSdkS3Port</c>, which is constructed only
/// by <see cref="AwsRoleClientFactory"/> after the gate is open and preflight has passed.
/// </summary>
public interface IS3Port
{
    RoleAlias Identity { get; }

    Task<PutResult> PutAsync(PutRequest request, CancellationToken ct);

    Task<ReadResult> GetVersionAsync(string bucket, string key, string versionId, CancellationToken ct);

    /// <summary>Unversioned GET. Used only by cases that check that latest reads are refused or never served
    /// in place of a requested version; never as a fallback.</summary>
    Task<ReadResult> GetLatestAsync(string bucket, string key, CancellationToken ct);

    Task<HeadResult> HeadAsync(string bucket, string key, string? versionId, bool checksumMode, CancellationToken ct);

    Task<CountResult> CountVersionsAsync(string bucket, string keyPrefix, CancellationToken ct);

    /// <summary>RV-04.7: in-progress multipart uploads under a key prefix (observer). Null count if truncated.</summary>
    Task<CountResult> CountMultipartUploadsAsync(string bucket, string keyPrefix, CancellationToken ct);

    /// <summary>RV-06.1 negative variant: presigns LOCALLY (no request) the same bound PUT with the presigner's
    /// WHEN_SUPPORTED checksum setting and returns only the signed header NAMES. The grant itself never leaves
    /// the method.</summary>
    IReadOnlyList<string> SignedHeaderNamesWhenSupported(string bucket, string key, long contentLength, string checksumSha256Base64);

    Task<ProviderResponse> ListObjectsAsync(string bucket, string prefix, CancellationToken ct);

    /// <summary>ListBuckets; names are returned only when they start with <paramref name="namePrefix"/>.</summary>
    Task<(ProviderResponse Response, IReadOnlyList<string>? Names)> ListBucketsAsync(string namePrefix, CancellationToken ct);

    Task<ProviderResponse> DeleteVersionAsync(string bucket, string key, string versionId, CancellationToken ct);

    /// <summary>Unversioned DELETE (creates a delete marker in a versioned bucket).</summary>
    Task<ProviderResponse> DeleteLatestAsync(string bucket, string key, CancellationToken ct);

    Task<ProviderResponse> PutVersionTagsAsync(string bucket, string key, string versionId, IReadOnlyDictionary<string, string> tags, CancellationToken ct);

    Task<TagResult> GetVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct);

    Task<ProviderResponse> DeleteVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct);

    /// <summary>Server-side copy of one exact source version with REPLACE tagging and no tags (ADR-017 D8),
    /// requesting the SHA-256 checksum.</summary>
    Task<PutResult> CopyVersionAsync(string sourceBucket, string sourceKey, string sourceVersionId, string destinationBucket, string destinationKey, CancellationToken ct);

    Task<ConfigResult> GetBucketConfigAsync(string bucket, BucketConfigKind kind, CancellationToken ct);

    /// <summary>RV-26: GetObjectAttributes (checksum, size) for an exact version.</summary>
    Task<AttributesResult> GetObjectAttributesAsync(string bucket, string key, string versionId, CancellationToken ct);

    /// <summary>RV-07.3 (observer): the configuration as returned, for a no-op-equivalent write-back.</summary>
    Task<(ProviderResponse Response, BucketConfigSnapshot? Snapshot)> ReadConfigSnapshotAsync(string bucket, BucketConfigKind kind, CancellationToken ct);

    /// <summary>RV-07.3 (runtime roles): attempts to write <paramref name="snapshot"/> back unchanged (or, for
    /// <see cref="BucketConfigKind.Acl"/>, a canned private ACL). Expected to be refused.</summary>
    Task<ProviderResponse> WriteEquivalentConfigAsync(string bucket, BucketConfigSnapshot snapshot, CancellationToken ct);

    /// <summary>Bound PUT grant signing Content-Length and x-amz-checksum-sha256 (lifetime ≤ 15 minutes).</summary>
    SensitiveGrant PresignBoundPut(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime);

    /// <summary>RV-13.3 only: a bound PUT grant whose lifetime (≤ 20 minutes) EXCEEDS the 900 s signature-age bound, so
    /// that a refusal after the bound but before expiry can only come from the bucket policy.</summary>
    SensitiveGrant PresignBoundPutForAgeBoundTest(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime);

    /// <summary>RV-13.3 only: an exact-version GET grant (≤ 10 minutes) that exceeds the 300 s download bound.</summary>
    SensitiveGrant PresignVersionGetForAgeBoundTest(string bucket, string key, string versionId, TimeSpan lifetime);

    /// <summary>RV-15.3 only (gp): a latest-version GET grant (lifetime 1–5 minutes), used to observe the
    /// <c>x-amz-delete-marker</c> response header after a delete marker. Never used for document reads.</summary>
    SensitiveGrant PresignLatestGetForMarkerCheck(string bucket, string key, TimeSpan lifetime);

    /// <summary>Exact-version GET grant (lifetime 1–5 minutes) with optional response overrides.</summary>
    SensitiveGrant PresignVersionGet(string bucket, string key, string versionId, TimeSpan lifetime, string? contentDisposition, string? cacheControl);

    Task<GrantResponse> SendGrantAsync(SensitiveGrant grant, GrantRequest request, CancellationToken ct);

    /// <summary>An unsigned HTTPS request (no credentials at all).</summary>
    Task<ProviderResponse> AnonymousAsync(HttpMethod method, string bucket, string? key, CancellationToken ct);
}

/// <summary>How a grant is sent: optional tampering (applied to an in-memory copy), the HTTP method, body and
/// extra headers.</summary>
public sealed record GrantRequest(
    GrantMutation Mutation,
    string? MutationValue,
    HttpMethod? MethodOverride,
    byte[]? Body,
    BodyMode BodyMode,
    IReadOnlyDictionary<string, string>? ExtraHeaders,
    SensitiveGrant? CredentialDonor = null);

public enum GrantMutation
{
    None,
    SwapKey,
    SwapBucketHost,
    SwapVersionId,
    RemoveVersionId,
    AlterSignature,
    AlterDate,
    AlterExpires,
    AlterSignedHeaders,
    SwapCredentialFromDonor,

    /// <summary>RV-04.7: adds the unsigned <c>uploads</c> subresource (initiate multipart upload).</summary>
    AddUploadsSubresource,
}

/// <summary>Result of obtaining a role session (STS AssumeRole from the operator's Identity Center session).</summary>
public sealed record RoleSessionResult(bool IsBlocked, string Reason, object? Credentials, DateTimeOffset? Expires = null);

public interface IRoleCredentialSource
{
    Task<RoleSessionResult> AssumeAsync(RoleAlias role, string? sessionPolicyJson, TimeSpan duration, CancellationToken ct);
}

public sealed record CallerIdentity(string Account, string Arn);

public sealed record IdentityResult(bool IsBlocked, string Reason, CallerIdentity? Identity);

public interface IIdentityVerifier
{
    Task<IdentityResult> GetCallerIdentityAsync(CancellationToken ct);
}

public sealed record InspectionResult(bool IsBlocked, bool Passed, string Reason)
{
    public static InspectionResult Blocked(string reason) => new(true, false, reason);

    public static InspectionResult Pass(string reason) => new(false, true, reason);

    public static InspectionResult Fail(string reason) => new(false, false, reason);
}

/// <summary>X-04: KMS key state, rotation, tags and key-policy hash (needs AWSSDK.KeyManagementService).</summary>
public interface IKeyInspector
{
    Task<InspectionResult> VerifyKeysAsync(Manifest.ResourceManifest manifest, CancellationToken ct);
}

/// <summary>X-06: IAM roles, trust, boundary, policies, no drtest-stop (needs AWSSDK.IdentityManagement).</summary>
public interface IRoleInspector
{
    Task<InspectionResult> VerifyRolesAsync(Manifest.ResourceManifest manifest, CancellationToken ct);
}

/// <summary>X-05 tag inventory (needs AWSSDK.ResourceGroupsTaggingAPI).</summary>
public interface IInventoryInspector
{
    Task<InspectionResult> VerifyTaggedInventoryAsync(Manifest.ResourceManifest manifest, CancellationToken ct);
}

/// <summary>X-07 live analyzer status (needs AWSSDK.AccessAnalyzer).</summary>
public interface IGovernanceInspector
{
    Task<InspectionResult> VerifyAnalyzerAsync(Manifest.ResourceManifest manifest, CancellationToken ct);
}
