using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageScanner.Fixtures;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>
/// Characterization of the local candidate against the D-02 checklist (docs/development/LOCAL_ENVIRONMENT.md).
/// These pin what SeaweedFS 4.56 actually does, so an image upgrade that changes it fails loudly. They are
/// evidence about this candidate only, not a statement about any production provider.
/// </summary>
public sealed class ProviderBehaviourTests(SeaweedFsFixture storage) : IDisposable
{
    private const string Bucket = SeaweedFsFixture.StagingBucket;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly AmazonS3Client _admin = storage.Client(storage.Admin);
    private readonly AmazonS3Client _signer = storage.Client(storage.UploadSigner);
    private readonly HttpClient _http = new();

    public void Dispose()
    {
        _admin.Dispose();
        _signer.Dispose();
        _http.Dispose();
    }

    private static string NewKey() => $"ws/{Guid.NewGuid():N}/{Guid.NewGuid():N}";

    private async Task<string> PutAsync(string key, string body) =>
        (await _admin.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = key, ContentBody = body }, _ct)).VersionId;

    private async Task<AmazonS3Exception> GetVersionFails(string key, string versionId) =>
        await Assert.ThrowsAsync<AmazonS3Exception>(async () =>
        {
            using var _ = await _admin.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = key, VersionId = versionId }, _ct);
        });

    [Fact]
    public async Task Version_ids_are_opaque_128_bit_hex_strings()
    {
        var version = await PutAsync(NewKey(), "synthetic");
        Assert.Matches("^[0-9a-f]{32}$", version);
    }

    [Fact]
    public async Task Unknown_malformed_crossed_and_deleted_versions_are_404_NoSuchVersion_never_another_version()
    {
        var first = NewKey();
        var second = NewKey();
        var v1 = await PutAsync(first, "one");
        await PutAsync(second, "two");

        foreach (var (key, version) in new[] { (first, new string('0', 32)), (first, "not-a-version"), (second, v1) })
        {
            var ex = await GetVersionFails(key, version);
            Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
            Assert.Equal("NoSuchVersion", ex.ErrorCode);
        }
        await _admin.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = first, VersionId = v1 }, _ct);
        Assert.Equal("NoSuchVersion", (await GetVersionFails(first, v1)).ErrorCode);
    }

    [Fact]
    public async Task A_wrong_sha256_checksum_header_is_rejected_with_BadDigest()
    {
        var ex = await Assert.ThrowsAsync<AmazonS3Exception>(() => _admin.PutObjectAsync(new PutObjectRequest
        {
            BucketName = Bucket,
            Key = NewKey(),
            ContentBody = "abc",
            ChecksumSHA256 = Convert.ToBase64String(new byte[32]),
        }, _ct));
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal("BadDigest", ex.ErrorCode);
    }

    [Fact]
    public async Task Conditional_create_if_none_match_is_enforced()
    {
        var key = NewKey();
        await PutAsync(key, "first");
        var ex = await Assert.ThrowsAsync<AmazonS3Exception>(() => _admin.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = key, ContentBody = "second", IfNoneMatch = "*" }, _ct));
        Assert.Equal(HttpStatusCode.PreconditionFailed, ex.StatusCode);
    }

    [Fact]
    public async Task Presigned_put_rejects_expired_tampered_and_key_swapped_signatures()
    {
        var key = NewKey();
        var url = _signer.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = Bucket, Key = key, Verb = HttpVerb.PUT, Expires = DateTime.UtcNow.AddMinutes(5), Protocol = Protocol.HTTP });
        var expired = _signer.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = Bucket, Key = key, Verb = HttpVerb.PUT, Expires = DateTime.UtcNow.AddSeconds(1), Protocol = Protocol.HTTP });
        await Task.Delay(TimeSpan.FromSeconds(2.5), _ct);

        foreach (var candidate in new[] { expired, url.Replace("X-Amz-Signature=", "X-Amz-Signature=0", StringComparison.Ordinal), url.Replace(key, key + "x", StringComparison.Ordinal) })
        {
            using var content = new ByteArrayContent([1]);
            using var response = await _http.PutAsync(candidate, content, _ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    /// <summary>
    /// Security review M1: a grant can be bound to the expected SHA-256 by signing the checksum header, so a
    /// replayed or leaked grant cannot place different bytes (before or after finalize).
    /// </summary>
    [Fact]
    public async Task A_presigned_put_signed_with_the_sha256_of_A_rejects_other_bytes()
    {
        var payloadA = Payloads.Clean("bound-A");
        var key = NewKey();
        var request = new GetPreSignedUrlRequest { BucketName = Bucket, Key = key, Verb = HttpVerb.PUT, Expires = DateTime.UtcNow.AddMinutes(5), Protocol = Protocol.HTTP };
        var checksum = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(payloadA));
        request.Headers["x-amz-checksum-sha256"] = checksum;
        var url = _signer.GetPreSignedURL(request);

        async Task<HttpStatusCode> Put(byte[] body, string? header)
        {
            using var message = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(body) };
            if (header is not null)
            {
                message.Headers.TryAddWithoutValidation("x-amz-checksum-sha256", header);
            }
            using var response = await _http.SendAsync(message, _ct);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await Put(payloadA, checksum));
        var payloadB = Payloads.Clean("bound-B");
        Assert.NotEqual(HttpStatusCode.OK, await Put(payloadB, checksum)); // body does not match the signed digest
        Assert.NotEqual(HttpStatusCode.OK, await Put(payloadB, Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(payloadB)))); // header is signed
        Assert.NotEqual(HttpStatusCode.OK, await Put(payloadB, null)); // signed header missing
        var versions = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, Prefix = key }, _ct);
        Assert.Single(versions.Versions);

        // Security review M2: finalize can read the stored digest from HEAD instead of downloading unscanned bytes.
        var head = await _admin.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = Bucket, Key = key, ChecksumMode = ChecksumMode.ENABLED }, _ct);
        TestContext.Current.SendDiagnosticMessage($"HEAD returns stored SHA-256: {head.ChecksumSHA256 == checksum}");
    }

    /// <summary>Security review M4: download responses are forced to an attachment that is not cached.</summary>
    [Fact]
    public async Task Response_header_overrides_on_a_presigned_get_are_honoured()
    {
        var key = NewKey();
        await PutAsync(key, "synthetic");
        var url = _admin.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = Bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddMinutes(1),
            Protocol = Protocol.HTTP,
            ResponseHeaderOverrides = new ResponseHeaderOverrides { ContentDisposition = "attachment", CacheControl = "no-store", ContentType = "application/octet-stream" },
        });
        using var response = await _http.GetAsync(url, _ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
    }

    /// <summary>
    /// RISK, recorded rather than hidden: a presigned PUT does not bound the body size (content-length-range is
    /// a POST-policy feature). Size enforcement is D01-T02/D02 work; the spike's reads are capped at 25 MB.
    /// </summary>
    [Fact]
    public async Task Presigned_put_does_not_bound_the_upload_size()
    {
        var url = _signer.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = Bucket, Key = NewKey(), Verb = HttpVerb.PUT, Expires = DateTime.UtcNow.AddMinutes(5), Protocol = Protocol.HTTP });
        using var content = new ByteArrayContent(new byte[2 * 1024 * 1024]);
        using var response = await _http.PutAsync(url, content, _ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
