using System.Net;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageScanner.Fixtures;
using DocRelay.Spikes.StorageScanner.Spike;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>Signed upload, version pinning and exact-version reads against the real local provider.</summary>
public sealed partial class VersionPinningTests(SeaweedFsFixture storage) : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly HttpClient _http = new();
    private readonly AmazonS3Client _signer = storage.Client(storage.UploadSigner);
    private readonly AmazonS3Client _reader = storage.Client(storage.ScanReader);
    private readonly AmazonS3Client _admin = storage.Client(storage.Admin);

    public void Dispose()
    {
        _http.Dispose();
        _signer.Dispose();
        _reader.Dispose();
        _admin.Dispose();
    }

    private StagingStore Staging(IAmazonS3? reader = null) => new(_signer, reader ?? _reader, SeaweedFsFixture.StagingBucket, storage.ServiceUrl);

    private async Task<HttpStatusCode> UploadAsync(UploadGrant grant, byte[] payload)
    {
        using var content = new ByteArrayContent(payload);
        using var response = await _http.PutAsync(grant.Url, content, _ct);
        return response.StatusCode;
    }

    [GeneratedRegex("^ws/[0-9a-f]{32}/[0-9a-f]{32}$")]
    private static partial Regex OpaqueKey();

    [Fact]
    public async Task Upload_grant_uses_a_random_opaque_workspace_scoped_key_and_accepts_a_signed_put()
    {
        var workspace = Guid.NewGuid();
        var grant = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        var other = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));

        Assert.Matches(OpaqueKey(), grant.Key.Value);
        Assert.StartsWith($"ws/{workspace:N}/", grant.Key.Value, StringComparison.Ordinal);
        Assert.NotEqual(grant.Key, other.Key);
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(grant, Payloads.Clean("upload")));
        // The grant never prints its URL (it is a bearer credential until it expires).
        Assert.DoesNotContain("X-Amz-Signature", grant.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(grant.Key.Value, grant.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_grant_cannot_be_used_to_read_the_object()
    {
        var grant = Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromMinutes(5));
        await UploadAsync(grant, Payloads.Clean("read-with-put-grant"));
        using var response = await _http.GetAsync(grant.Url, _ct);
        Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"GET with a PUT grant: {response.StatusCode}");
    }

    [Fact]
    public async Task Pinning_records_the_exact_version_size_and_sha256_of_the_uploaded_bytes()
    {
        var payload = Payloads.Clean("pin");
        var grant = Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromMinutes(5));
        await UploadAsync(grant, payload);

        var pinned = await Staging().PinAsync(grant.Key, _ct);

        Assert.True(pinned.IsSuccess, pinned.Diagnostic);
        Assert.Equal(payload.Length, pinned.Value!.Size);
        Assert.Equal(Payloads.Sha256(payload), pinned.Value.Sha256);
        Assert.False(string.IsNullOrEmpty(pinned.Value.VersionId));
        var read = await Staging().ReadExactAsync(pinned.Value, _ct);
        Assert.True(read.IsSuccess, read.Diagnostic);
        Assert.Equal(payload, read.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("null")]
    public async Task A_missing_version_id_is_rejected_before_any_storage_request(string? versionId)
    {
        // The reader points at a closed port: any storage call would surface as StorageUnavailable, so
        // VersionMissing proves the check happens before a request (no unversioned "latest" GET).
        using var unreachable = new AmazonS3Client(new Amazon.Runtime.BasicAWSCredentials("SYNTHETIC", "SYNTHETIC"), new AmazonS3Config { ServiceURL = "http://127.0.0.1:9", ForcePathStyle = true, AuthenticationRegion = "us-east-1", MaxErrorRetry = 0 });
        var pinned = new PinnedObject(ObjectKey.NewFor(Guid.NewGuid()), versionId!, 10, Payloads.Sha256([1, 2, 3]));

        var read = await Staging(unreachable).ReadExactAsync(pinned, _ct);

        Assert.Equal(FailureCode.VersionMissing, read.Failure);
    }

    [Fact]
    public async Task An_unknown_version_id_is_not_found_and_never_falls_back_to_latest()
    {
        var grant = Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromMinutes(5));
        var payload = Payloads.Clean("unknown-version");
        await UploadAsync(grant, payload);
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;

        var read = await Staging().ReadExactAsync(pinned with { VersionId = new string('0', pinned.VersionId.Length) }, _ct);

        Assert.Equal(FailureCode.VersionNotFound, read.Failure);
        Assert.Null(read.Value);
    }

    [Fact]
    public async Task A_deleted_pinned_version_cannot_be_read()
    {
        var grant = Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromMinutes(5));
        await UploadAsync(grant, Payloads.Clean("deleted-version"));
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;
        await _admin.DeleteObjectAsync(new DeleteObjectRequest { BucketName = SeaweedFsFixture.StagingBucket, Key = pinned.Key.Value, VersionId = pinned.VersionId }, _ct);

        var read = await Staging().ReadExactAsync(pinned, _ct);

        Assert.Equal(FailureCode.VersionNotFound, read.Failure);
    }

    [Fact]
    public async Task A_version_id_of_an_unrelated_key_does_not_authorize_access()
    {
        var workspace = Guid.NewGuid();
        var first = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        var second = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        await UploadAsync(first, Payloads.Clean("first-key"));
        var secondPayload = Payloads.Clean("second-key");
        await UploadAsync(second, secondPayload);
        var firstPinned = (await Staging().PinAsync(first.Key, _ct)).Value!;
        var secondPinned = (await Staging().PinAsync(second.Key, _ct)).Value!;

        // The version of key 1 presented for key 2 (with key 2's real digest): must not resolve.
        var crossed = await Staging().ReadExactAsync(secondPinned with { VersionId = firstPinned.VersionId }, _ct);

        Assert.NotNull(crossed.Failure);
        Assert.Contains(crossed.Failure, new FailureCode?[] { FailureCode.VersionNotFound, FailureCode.IntegrityMismatch });
        Assert.Null(crossed.Value);
    }

    [Fact]
    public async Task A_sha256_mismatch_is_rejected_and_returns_no_bytes()
    {
        var grant = Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromMinutes(5));
        await UploadAsync(grant, Payloads.Clean("sha-mismatch"));
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;

        var read = await Staging().ReadExactAsync(pinned with { Sha256 = Payloads.Sha256([9, 9, 9]) }, _ct);

        Assert.Equal(FailureCode.IntegrityMismatch, read.Failure);
        Assert.Null(read.Value);
    }

    [Fact]
    public async Task A_size_mismatch_is_rejected()
    {
        var grant = Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromMinutes(5));
        await UploadAsync(grant, Payloads.Clean("size-mismatch"));
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;

        var read = await Staging().ReadExactAsync(pinned with { Size = pinned.Size + 1 }, _ct);

        Assert.Equal(FailureCode.IntegrityMismatch, read.Failure);
    }

    [Fact]
    public async Task Pinning_a_key_that_was_never_uploaded_fails_closed()
    {
        var pinned = await Staging().PinAsync(ObjectKey.NewFor(Guid.NewGuid()), _ct);
        Assert.Equal(FailureCode.VersionNotFound, pinned.Failure);
    }

    [Fact]
    public async Task An_empty_object_is_never_pinned()
    {
        var grant = Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromMinutes(5));
        await UploadAsync(grant, []);
        var pinned = await Staging().PinAsync(grant.Key, _ct);
        Assert.Equal(FailureCode.EmptyObject, pinned.Failure);
    }

    /// <summary>Injected (deterministic): transport/client failures map to a code, never an exception.</summary>
    [Theory]
    [InlineData("timeout")]
    [InlineData("client")]
    [InlineData("canceled-not-by-caller")]
    public async Task Transport_timeouts_and_client_errors_become_failure_codes_not_exceptions(string fault)
    {
        Exception error = fault switch
        {
            "timeout" => new TimeoutException("injected"),
            "client" => new Amazon.Runtime.AmazonClientException("injected"),
            _ => new OperationCanceledException("injected"),
        };
        var (reader, _) = S3Interceptor.Wrap(target: null, (method, _, _) =>
            method.Name == nameof(IAmazonS3.GetObjectAsync) ? Task.FromException<GetObjectResponse>(error) : null);
        var pinned = new PinnedObject(ObjectKey.NewFor(Guid.NewGuid()), "some-version", 3, Payloads.Sha256([1, 2, 3]));

        var read = await Staging(reader).ReadExactAsync(pinned, _ct);

        Assert.Equal(FailureCode.StorageUnavailable, read.Failure);
    }

    [Fact]
    public void Upload_grants_are_short_lived()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromMinutes(16)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.Zero));
    }

    [Fact]
    public async Task Scoped_credentials_the_signer_cannot_read_staging_and_the_scan_reader_cannot_touch_clean()
    {
        var grant = Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromMinutes(5));
        await UploadAsync(grant, Payloads.Clean("scopes"));

        // SAD §08: the application signer cannot read unscanned objects.
        var signerRead = await Assert.ThrowsAsync<AmazonS3Exception>(() => _signer.GetObjectAsync(SeaweedFsFixture.StagingBucket, grant.Key.Value, _ct));
        Assert.Equal(HttpStatusCode.Forbidden, signerRead.StatusCode);
        // The scanner-side reader has no clean-bucket access and cannot write staging.
        var readerClean = await Assert.ThrowsAsync<AmazonS3Exception>(() => _reader.PutObjectAsync(new PutObjectRequest { BucketName = SeaweedFsFixture.CleanBucket, Key = grant.Key.Value, ContentBody = "x" }, _ct));
        Assert.Equal(HttpStatusCode.Forbidden, readerClean.StatusCode);
        var readerWrite = await Assert.ThrowsAsync<AmazonS3Exception>(() => _reader.PutObjectAsync(new PutObjectRequest { BucketName = SeaweedFsFixture.StagingBucket, Key = grant.Key.Value, ContentBody = "x" }, _ct));
        Assert.Equal(HttpStatusCode.Forbidden, readerWrite.StatusCode);
        // The download signer reads clean only.
        using var downloadSigner = storage.Client(storage.DownloadSigner);
        var downloadStaging = await Assert.ThrowsAsync<AmazonS3Exception>(() => downloadSigner.GetObjectAsync(SeaweedFsFixture.StagingBucket, grant.Key.Value, _ct));
        Assert.Equal(HttpStatusCode.Forbidden, downloadStaging.StatusCode);
    }
}
