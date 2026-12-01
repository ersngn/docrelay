using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;

namespace DocRelay.Spikes.StorageScanner.Spike;

/*
 * EXPERIMENTAL (D01-T01 spike). Version-pinned private object storage (SAD §08, ADR-004):
 *  - staging: signed PUT grants for random opaque, workspace-prefixed keys; finalize-time pinning of the exact
 *    VersionId + SHA-256; exact-version reads only (no unversioned GET is ever issued for a pinned object);
 *  - clean: write the exact scanned bytes to a new opaque key, read the new version back and verify it;
 *    download grants are pinned to that clean version.
 * Not a production adapter: no persistence, quota, retries or reconciliation (D02/D03).
 */

/// <summary>Random opaque key under a workspace prefix: <c>ws/{workspaceId:N}/{128-bit random hex}</c>. No file names.</summary>
public sealed record ObjectKey(Guid WorkspaceId, string Value)
{
    public static ObjectKey NewFor(Guid workspaceId) =>
        new(workspaceId, $"ws/{workspaceId:N}/{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}");

    public override string ToString() => "ObjectKey(redacted)";
}

/// <summary>
/// A presigned PUT. The URL is a bearer credential until it expires and is never printed.
/// <see cref="RequiredHeaders"/> are signed headers the client must send unchanged (bound grants only).
/// </summary>
public sealed record UploadGrant(ObjectKey Key, Uri Url, DateTimeOffset ExpiresAt)
{
    public IReadOnlyDictionary<string, string> RequiredHeaders { get; init; } = new Dictionary<string, string>();

    public override string ToString() => $"UploadGrant(redacted, expires {ExpiresAt:O})";
}

/// <summary>
/// D01-T02: a browser form upload (S3 POST policy). <see cref="Fields"/> must be sent as form fields before the
/// file part. The signed policy has conditions for bucket, exact key, content-length-range and (optionally) the
/// SHA-256. Fields WITHOUT a policy condition (acl, metadata, redirects, SSE-C…) are not covered by these
/// conditions; how the provider treats them is characterised in UploadBoundsTests. The fields are a bearer
/// credential until expiry and are never printed.
/// </summary>
public sealed record PostUploadGrant(ObjectKey Key, Uri Url, IReadOnlyDictionary<string, string> Fields, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"PostUploadGrant(redacted, expires {ExpiresAt:O})";
}

/// <summary>The exact staging object identity bound at finalize: key, concrete version, size and SHA-256 (hex).</summary>
public sealed record PinnedObject(ObjectKey Key, string VersionId, long Size, string Sha256)
{
    public override string ToString() => $"PinnedObject(redacted, {Size} bytes)";
}

/// <summary>An object written to clean storage and verified against the scanned bytes.</summary>
public sealed record CleanObject(ObjectKey Key, string VersionId, long Size, string Sha256)
{
    public override string ToString() => $"CleanObject(redacted, {Size} bytes)";
}

/// <summary>
/// Proof that exactly the pinned bytes were scanned clean. It can only be created from a clean scan of bytes
/// whose size and SHA-256 equal the pinned identity, so a verdict never transfers to another version.
/// </summary>
public sealed class CleanVerdict
{
    private CleanVerdict(PinnedObject target) => Target = target;

    public PinnedObject Target { get; }

    public static CleanVerdict? For(PinnedObject pinned, byte[] scannedBytes, ScanResult scan) =>
        scan is { Verdict: ScanVerdict.Clean, Failure: null }
        && scannedBytes.LongLength == pinned.Size
        && Digest.Sha256(scannedBytes) == pinned.Sha256
            ? new CleanVerdict(pinned)
            : null;

    public override string ToString() => "CleanVerdict(redacted)";
}

internal static class Digest
{
    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>A 64-character lowercase hex SHA-256 as the base64 form S3 checksum headers use; null if malformed.</summary>
    public static string? TryBase64FromHex(string? hex) =>
        hex is { Length: 64 } && hex.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            ? Convert.ToBase64String(Convert.FromHexString(hex))
            : null;

    /// <summary>S3 uses the literal "null" for objects written while versioning was off: never a pin.</summary>
    public static bool IsConcreteVersion(string? versionId) =>
        !string.IsNullOrWhiteSpace(versionId) && !string.Equals(versionId, "null", StringComparison.Ordinal);
}

public sealed class StagingStore(IAmazonS3 signer, IAmazonS3 reader, string bucket, string serviceUrl, long maxBytes = SpikeLimits.MaxFileBytes)
{
    private static readonly TimeSpan MaxGrantLifetime = TimeSpan.FromMinutes(15);

    public UploadGrant CreateUploadGrant(Guid workspaceId, TimeSpan lifetime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lifetime, MaxGrantLifetime);
        var key = ObjectKey.NewFor(workspaceId);
        var expires = DateTimeOffset.UtcNow.Add(lifetime);
        var url = signer.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = key.Value,
            Verb = HttpVerb.PUT,
            Expires = expires.UtcDateTime,
            Protocol = serviceUrl.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTPS : Protocol.HTTP,
        });
        return new UploadGrant(key, new Uri(url), expires);
    }

    /// <summary>
    /// D01-T02 provider-enforced upload bound (R1/R2) and the PROPOSED PREFERRED upload grant candidate (subject to
    /// D01-T03 provider verification and owner approval; not a production decision): a PUT grant that signs the
    /// exact declared
    /// <c>Content-Length</c> and <c>x-amz-checksum-sha256</c>. On SeaweedFS 4.56 the provider was shown to reject
    /// any other length (including a chunked body without a length) and any other bytes; other providers must be
    /// re-tested (D01-T03). The declared size must be within 1..the store's bound (default
    /// <see cref="SpikeLimits.MaxFileBytes"/>); otherwise nothing is signed.
    /// </summary>
    public Outcome<UploadGrant> CreateBoundUploadGrant(Guid workspaceId, long declaredSize, string declaredSha256Hex, TimeSpan lifetime)
    {
        CheckLifetime(lifetime);
        if (declaredSize <= 0)
        {
            return Outcome<UploadGrant>.Fail(FailureCode.EmptyObject);
        }
        if (declaredSize > maxBytes)
        {
            return Outcome<UploadGrant>.Fail(FailureCode.TooLarge);
        }
        if (Digest.TryBase64FromHex(declaredSha256Hex) is not { } checksum)
        {
            return Outcome<UploadGrant>.Fail(FailureCode.InvalidDeclaration);
        }
        var key = ObjectKey.NewFor(workspaceId);
        var expires = DateTimeOffset.UtcNow.Add(lifetime);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = key.Value,
            Verb = HttpVerb.PUT,
            Expires = expires.UtcDateTime,
            Protocol = ProtocolOf(serviceUrl),
        };
        request.Headers["Content-Length"] = declaredSize.ToString(CultureInfo.InvariantCulture);
        request.Headers["x-amz-checksum-sha256"] = checksum;
        var url = signer.GetPreSignedURL(request);
        return Outcome<UploadGrant>.Ok(new UploadGrant(key, new Uri(url), expires)
        {
            RequiredHeaders = new Dictionary<string, string> { ["x-amz-checksum-sha256"] = checksum },
        });
    }

    /// <summary>
    /// D01-T02 EXPERIMENTAL browser-form grant (characterization only; not production-approved): a SigV4 POST
    /// policy with the exact key, <c>content-length-range</c> 1..the store's bound (default
    /// <see cref="SpikeLimits.MaxFileBytes"/>) and, ONLY if a digest is passed, the SHA-256. Weaker than
    /// <see cref="CreateBoundUploadGrant"/>: it bounds a RANGE, not the exact declared size, the checksum is
    /// optional, and on SeaweedFS 4.56 unconditioned fields (Content-Type, tagging, success_action_redirect) are
    /// accepted (R22). With extra conditions, Content-Type can be pinned and success_action_redirect can be pinned or
    /// forced empty; any condition on tagging makes the policy unusable, so tagging cannot be constrained
    /// (UploadBoundsTests).
    /// <paramref name="signingCredentials"/> must be the upload signer's (spike: passed explicitly).
    /// </summary>
    public Outcome<PostUploadGrant> CreatePostUploadGrant(Guid workspaceId, AWSCredentials signingCredentials, TimeSpan lifetime, string? declaredSha256Hex = null)
    {
        CheckLifetime(lifetime);
        string? checksum = null;
        if (declaredSha256Hex is not null && (checksum = Digest.TryBase64FromHex(declaredSha256Hex)) is null)
        {
            return Outcome<PostUploadGrant>.Fail(FailureCode.InvalidDeclaration);
        }
        var key = ObjectKey.NewFor(workspaceId);
        var expires = DateTimeOffset.UtcNow.Add(lifetime);
        var conditions = new List<object>
        {
            new Dictionary<string, string> { ["bucket"] = bucket },
            new Dictionary<string, string> { ["key"] = key.Value },
            new object[] { "content-length-range", 1, maxBytes },
        };
        if (checksum is not null)
        {
            conditions.Add(new Dictionary<string, string> { ["x-amz-checksum-algorithm"] = "SHA256" });
            conditions.Add(new Dictionary<string, string> { ["x-amz-checksum-sha256"] = checksum });
        }
        var policy = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["expiration"] = expires.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["conditions"] = conditions,
        });
        var signed = S3PostUploadSignedPolicy.GetSignedPolicy(policy, signingCredentials, "us-east-1");
        var fields = new Dictionary<string, string>
        {
            ["key"] = key.Value,
            ["policy"] = signed.Policy,
            ["x-amz-algorithm"] = signed.Algorithm,
            ["x-amz-credential"] = signed.Credential,
            ["x-amz-date"] = signed.Date,
            ["x-amz-signature"] = signed.Signature,
        };
        if (checksum is not null)
        {
            fields["x-amz-checksum-algorithm"] = "SHA256";
            fields["x-amz-checksum-sha256"] = checksum;
        }
        return Outcome<PostUploadGrant>.Ok(new PostUploadGrant(key, new Uri($"{serviceUrl.TrimEnd('/')}/{bucket}"), fields, expires));
    }

    private static void CheckLifetime(TimeSpan lifetime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lifetime, MaxGrantLifetime);
    }

    private static Protocol ProtocolOf(string url) => url.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTPS : Protocol.HTTP;

    /// <summary>
    /// Finalize-time pin: HEAD discovers the version just uploaded; the content of THAT version is read and
    /// hashed. From here on only the pinned version is ever read.
    /// </summary>
    public async Task<Outcome<PinnedObject>> PinAsync(ObjectKey key, CancellationToken cancellationToken)
    {
        GetObjectMetadataResponse head;
        try
        {
            head = await reader.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = bucket, Key = key.Value }, cancellationToken);
        }
        catch (Exception ex) when (Classify(ex) is { } failure)
        {
            return Outcome<PinnedObject>.Fail(failure);
        }
        if (!Digest.IsConcreteVersion(head.VersionId))
        {
            // Versioning is not guaranteed for this object: fail closed (fallback: mediated upload, SAD §08).
            return Outcome<PinnedObject>.Fail(FailureCode.VersionMissing);
        }
        if (head.ContentLength == 0)
        {
            return Outcome<PinnedObject>.Fail(FailureCode.EmptyObject);
        }
        if (head.ContentLength > maxBytes)
        {
            return Outcome<PinnedObject>.Fail(FailureCode.TooLarge);
        }
        var content = await GetVersionAsync(key, head.VersionId, cancellationToken);
        if (content.Value is not { } bytes)
        {
            return Outcome<PinnedObject>.Fail(content.Failure!.Value);
        }
        return Outcome<PinnedObject>.Ok(new PinnedObject(key, head.VersionId, bytes.LongLength, Digest.Sha256(bytes)));
    }

    /// <summary>Reads exactly the pinned version and verifies size and SHA-256. Never reads "latest".</summary>
    public async Task<Outcome<byte[]>> ReadExactAsync(PinnedObject pinned, CancellationToken cancellationToken)
    {
        if (!Digest.IsConcreteVersion(pinned.VersionId))
        {
            return Outcome<byte[]>.Fail(FailureCode.VersionMissing);
        }
        if (pinned.Size > maxBytes)
        {
            return Outcome<byte[]>.Fail(FailureCode.TooLarge);
        }
        var content = await GetVersionAsync(pinned.Key, pinned.VersionId, cancellationToken);
        if (content.Value is not { } bytes)
        {
            return content;
        }
        return bytes.LongLength == pinned.Size && Digest.Sha256(bytes) == pinned.Sha256
            ? Outcome<byte[]>.Ok(bytes)
            : Outcome<byte[]>.Fail(FailureCode.IntegrityMismatch);
    }

    private async Task<Outcome<byte[]>> GetVersionAsync(ObjectKey key, string versionId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await reader.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key.Value, VersionId = versionId }, cancellationToken);
            if (!string.Equals(response.VersionId, versionId, StringComparison.Ordinal))
            {
                // The provider answered with a different version than requested: never accept it.
                return Outcome<byte[]>.Fail(FailureCode.VersionNotFound);
            }
            return await ReadBoundedAsync(response.ResponseStream, maxBytes, cancellationToken) is { } bytes
                ? Outcome<byte[]>.Ok(bytes)
                : Outcome<byte[]>.Fail(FailureCode.TooLarge);
        }
        catch (Exception ex) when (Classify(ex) is { } failure)
        {
            return Outcome<byte[]>.Fail(failure);
        }
    }

    internal static async Task<byte[]?> ReadBoundedAsync(Stream stream, long maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Maps provider/transport errors to codes; the provider's message is never kept.</summary>
    internal static FailureCode? Classify(Exception ex) => ex switch
    {
        AmazonS3Exception { StatusCode: HttpStatusCode.NotFound } => FailureCode.VersionNotFound,
        // An unknown or malformed version id is answered 400 InvalidArgument by some providers.
        AmazonS3Exception { StatusCode: HttpStatusCode.BadRequest } => FailureCode.VersionNotFound,
        AmazonS3Exception { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } => FailureCode.StorageDenied,
        // Transport/client failures and timeouts: fail closed, never throw. This includes the caller's own
        // cancellation, which the spike does not distinguish from a storage fault (retry accounting: D03).
        AmazonServiceException or AmazonClientException or HttpRequestException or IOException or OperationCanceledException or TimeoutException => FailureCode.StorageUnavailable,
        _ => null,
    };
}

public sealed class CleanStore(IAmazonS3 promoter, IAmazonS3 downloadSigner, string bucket, string serviceUrl)
{
    private static readonly TimeSpan MaxDownloadLifetime = TimeSpan.FromMinutes(5); // SAD §07: 1-5 min

    /// <summary>
    /// Writes exactly the verified bytes to a new opaque clean key, then reads the new version back and
    /// compares it with the scanned digest. Any failure yields no <see cref="CleanObject"/>.
    /// </summary>
    public async Task<Outcome<CleanObject>> PromoteAsync(CleanVerdict verdict, byte[] bytes, CancellationToken cancellationToken)
    {
        if (bytes.LongLength != verdict.Target.Size || Digest.Sha256(bytes) != verdict.Target.Sha256)
        {
            return Outcome<CleanObject>.Fail(FailureCode.IntegrityMismatch);
        }
        var key = ObjectKey.NewFor(verdict.Target.Key.WorkspaceId);
        string versionId;
        try
        {
            using var body = new MemoryStream(bytes, writable: false);
            // The stored type is fixed; the uploader never chooses the served Content-Type.
            var put = await promoter.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = key.Value, InputStream = body, AutoCloseStream = false, ContentType = "application/octet-stream" }, cancellationToken);
            versionId = put.VersionId;
        }
        catch (Exception ex) when (StagingStore.Classify(ex) is not null)
        {
            return Outcome<CleanObject>.Fail(FailureCode.PromotionFailed);
        }
        if (!Digest.IsConcreteVersion(versionId))
        {
            return Outcome<CleanObject>.Fail(FailureCode.PromotionFailed);
        }
        try
        {
            using var readBack = await promoter.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key.Value, VersionId = versionId }, cancellationToken);
            var stored = await StagingStore.ReadBoundedAsync(readBack.ResponseStream, bytes.LongLength, cancellationToken);
            if (readBack.VersionId != versionId || stored is null || Digest.Sha256(stored) != verdict.Target.Sha256)
            {
                return Outcome<CleanObject>.Fail(FailureCode.CleanVerificationFailed);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The PUT already succeeded: ANY failure to verify the written version (classified or not, e.g. a
            // null response stream) must end as a failure outcome, never an escaping exception. The physical
            // object stays and is unverified: reconciliation is D03 work.
            return Outcome<CleanObject>.Fail(FailureCode.CleanVerificationFailed);
        }
        return Outcome<CleanObject>.Ok(new CleanObject(key, versionId, bytes.LongLength, verdict.Target.Sha256));
    }

    /// <summary>A short-lived GET pinned to the clean version; a non-concrete version id fails closed.</summary>
    public Outcome<Uri> CreateDownloadGrant(CleanObject clean, TimeSpan lifetime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lifetime, MaxDownloadLifetime);
        // CleanObject is publicly constructible in this spike, so the type alone proves nothing (CR-01): a
        // non-concrete version would yield an UNVERSIONED grant for the mutable latest object. Fail closed
        // before the SDK is called. Production must also authorize the workspace before signing (D04).
        if (!Digest.IsConcreteVersion(clean.VersionId))
        {
            return Outcome<Uri>.Fail(FailureCode.VersionMissing);
        }
        return Outcome<Uri>.Ok(new Uri(downloadSigner.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = clean.Key.Value,
            VersionId = clean.VersionId,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.Add(lifetime),
            // SAD §08: attachment, never cached. nosniff cannot be set via S3 overrides (proxy/CDN, D-02).
            ResponseHeaderOverrides = new ResponseHeaderOverrides { ContentDisposition = "attachment", CacheControl = "no-store", ContentType = "application/octet-stream" },
            Protocol = serviceUrl.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTPS : Protocol.HTTP,
        })));
    }
}
