using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageScanner.Fixtures;
using DocRelay.Spikes.StorageScanner.Spike;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>
/// The central invariant (SAD §08, ADR-004): the bytes released from clean storage are exactly the bytes
/// that were validated and scanned. Real storage provider and real scanner. This is the storage/scanner
/// contribution to API-10 only; the full API-10 scenario needs D02/D03.
/// </summary>
public sealed class PromotionTests(SeaweedFsFixture storage, ClamAvFixture clamav) : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly HttpClient _http = new();
    private readonly AmazonS3Client _signer = storage.Client(storage.UploadSigner);
    private readonly AmazonS3Client _reader = storage.Client(storage.ScanReader);
    private readonly AmazonS3Client _promoter = storage.Client(storage.Promoter);
    private readonly AmazonS3Client _downloadSigner = storage.Client(storage.DownloadSigner);
    private readonly AmazonS3Client _admin = storage.Client(storage.Admin);

    public void Dispose()
    {
        _http.Dispose();
        foreach (var client in new[] { _signer, _reader, _promoter, _downloadSigner, _admin })
        {
            client.Dispose();
        }
    }

    private StagingStore Staging() => new(_signer, _reader, SeaweedFsFixture.StagingBucket, storage.ServiceUrl);

    private CleanStore Clean(AmazonS3Client? promoter = null) => new(promoter ?? _promoter, _downloadSigner, SeaweedFsFixture.CleanBucket, storage.ServiceUrl);

    private ClamdScanner RealScanner() => new(new ClamdOptions(clamav.Host, clamav.Port, ClamdOptions.DefaultTimeout));

    private async Task<HttpStatusCode> UploadAsync(UploadGrant grant, byte[] payload)
    {
        using var content = new ByteArrayContent(payload);
        using var response = await _http.PutAsync(grant.Url, content, _ct);
        return response.StatusCode;
    }

    private async Task<int> CleanObjectsUnder(Guid workspace)
    {
        var listed = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = SeaweedFsFixture.CleanBucket, Prefix = $"ws/{workspace:N}/" }, _ct);
        return listed.Versions?.Count ?? 0;
    }

    [Fact]
    public async Task Overwrite_after_pinning_the_pinned_bytes_are_the_only_bytes_scanned_promoted_and_served()
    {
        var workspace = Guid.NewGuid();
        var payloadA = Payloads.Clean("payload-A");
        var payloadB = Payloads.Clean("payload-B-overwrite");

        // 1-3: signed grant, upload A, pin exact version + SHA-256 of A.
        var grant = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(grant, payloadA));
        var pinnedA = (await Staging().PinAsync(grant.Key, _ct)).Value!;
        Assert.Equal(Payloads.Sha256(payloadA), pinnedA.Sha256);

        // 4-5: replay the still-valid grant with different bytes B: accepted as a NEW version.
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(grant, payloadB));
        var latest = await _admin.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = SeaweedFsFixture.StagingBucket, Key = grant.Key.Value }, _ct);
        Assert.NotEqual(pinnedA.VersionId, latest.VersionId);
        Assert.Equal(payloadB.Length, latest.ContentLength);

        // 6-9: read the pinned version explicitly, scan exactly those bytes, promote.
        var recording = new RecordingScanner(RealScanner());
        var outcome = await new PromotionPipeline(Staging(), recording, Clean()).RunAsync(pinnedA, _ct);

        Assert.True(outcome.IsSuccess, outcome.Diagnostic);
        Assert.Equal([Payloads.Sha256(payloadA)], recording.ScannedSha256);

        // 10: the clean object is exactly A, by content and digest, at a pinned clean version.
        var clean = outcome.Value!;
        Assert.Equal(pinnedA.Sha256, clean.Sha256);
        using var get = await _promoter.GetObjectAsync(new GetObjectRequest { BucketName = SeaweedFsFixture.CleanBucket, Key = clean.Key.Value, VersionId = clean.VersionId }, _ct);
        using var buffer = new MemoryStream();
        await get.ResponseStream.CopyToAsync(buffer, _ct);
        Assert.Equal(payloadA, buffer.ToArray());
        Assert.StartsWith($"ws/{workspace:N}/", clean.Key.Value, StringComparison.Ordinal);
        Assert.NotEqual(grant.Key.Value, clean.Key.Value);
    }

    [Fact]
    public async Task The_download_grant_is_pinned_to_the_clean_version_not_the_mutable_latest_object()
    {
        var workspace = Guid.NewGuid();
        var payload = Payloads.Clean("download");
        var grant = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        await UploadAsync(grant, payload);
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;
        var clean = (await new PromotionPipeline(Staging(), RealScanner(), Clean()).RunAsync(pinned, _ct)).Value!;

        // Something later writes a different latest version under the same clean key.
        await _admin.PutObjectAsync(new PutObjectRequest { BucketName = SeaweedFsFixture.CleanBucket, Key = clean.Key.Value, ContentBody = "not the scanned bytes" }, _ct);

        var url = Clean().CreateDownloadGrant(clean, TimeSpan.FromMinutes(1)).Value!;
        using var response = await _http.GetAsync(url, _ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(payload, await response.Content.ReadAsByteArrayAsync(_ct));
        // SAD §08 download rules: attachment, never cached, no uploader-chosen content type.
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Infected_content_is_never_promoted_and_yields_no_downloadable_object()
    {
        var workspace = Guid.NewGuid();
        var grant = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        await UploadAsync(grant, Payloads.Eicar());
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;

        var outcome = await new PromotionPipeline(Staging(), RealScanner(), Clean()).RunAsync(pinned, _ct);

        Assert.Equal(FailureCode.Infected, outcome.Failure);
        Assert.Null(outcome.Value); // no CleanObject, so the pipeline offers nothing to sign a download for
        Assert.Equal(0, await CleanObjectsUnder(workspace));
    }

    [Fact]
    public async Task A_scanner_timeout_never_promotes()
    {
        var workspace = Guid.NewGuid();
        var grant = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        await UploadAsync(grant, Payloads.Clean("hung-scanner"));
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;
        await using var hung = FakeClamd.Hanging();

        var outcome = await new PromotionPipeline(Staging(), new ClamdScanner(new ClamdOptions("127.0.0.1", hung.Port, TimeSpan.FromMilliseconds(300))), Clean()).RunAsync(pinned, _ct);

        Assert.Equal(FailureCode.ScanTimeout, outcome.Failure);
        Assert.Equal(0, await CleanObjectsUnder(workspace));
    }

    [Fact]
    public async Task An_unavailable_scanner_never_promotes()
    {
        var workspace = Guid.NewGuid();
        var grant = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        await UploadAsync(grant, Payloads.Clean("no-scanner"));
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;

        var outcome = await new PromotionPipeline(Staging(), new ClamdScanner(new ClamdOptions("127.0.0.1", 9, TimeSpan.FromSeconds(2))), Clean()).RunAsync(pinned, _ct);

        Assert.Equal(FailureCode.ScannerUnavailable, outcome.Failure);
        Assert.Equal(0, await CleanObjectsUnder(workspace));
    }

    [Fact]
    public async Task A_deleted_pinned_version_cannot_be_promoted()
    {
        var workspace = Guid.NewGuid();
        var grant = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        await UploadAsync(grant, Payloads.Clean("deleted"));
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;
        await UploadAsync(grant, Payloads.Clean("newer"));
        await _admin.DeleteObjectAsync(new DeleteObjectRequest { BucketName = SeaweedFsFixture.StagingBucket, Key = pinned.Key.Value, VersionId = pinned.VersionId }, _ct);

        var outcome = await new PromotionPipeline(Staging(), RealScanner(), Clean()).RunAsync(pinned, _ct);

        Assert.Equal(FailureCode.VersionNotFound, outcome.Failure);
        Assert.Equal(0, await CleanObjectsUnder(workspace));
    }

    [Fact]
    public async Task A_clean_verdict_for_one_version_cannot_authorize_another_versions_bytes()
    {
        var workspace = Guid.NewGuid();
        var grant = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        var payloadA = Payloads.Clean("verdict-A");
        await UploadAsync(grant, payloadA);
        var pinnedA = (await Staging().PinAsync(grant.Key, _ct)).Value!;
        var verdictA = CleanVerdict.For(pinnedA, payloadA, await RealScanner().ScanAsync(payloadA, _ct));
        Assert.NotNull(verdictA);

        var promoted = await Clean().PromoteAsync(verdictA, Payloads.Eicar(), _ct);

        Assert.Equal(FailureCode.IntegrityMismatch, promoted.Failure);
        Assert.Equal(0, await CleanObjectsUnder(workspace));
    }

    [Fact]
    public async Task Only_a_clean_scan_of_the_exact_pinned_bytes_produces_a_verdict()
    {
        var pinned = new PinnedObject(ObjectKey.NewFor(Guid.NewGuid()), "v1", 3, Payloads.Sha256([1, 2, 3]));
        Assert.Null(CleanVerdict.For(pinned, [1, 2, 3], ScanResult.Infected("Eicar-Test-Signature")));
        Assert.Null(CleanVerdict.For(pinned, [1, 2, 3], ScanResult.Failed(FailureCode.ScanTimeout)));
        Assert.Null(CleanVerdict.For(pinned, [1, 2, 4], ScanResult.Clean()));
        Assert.NotNull(CleanVerdict.For(pinned, [1, 2, 3], ScanResult.Clean()));
    }

    [Fact]
    public async Task A_failed_promotion_yields_no_clean_object_and_therefore_no_download_grant()
    {
        var workspace = Guid.NewGuid();
        var grant = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        await UploadAsync(grant, Payloads.Clean("promotion-denied"));
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;

        // The scan reader has no write permission on clean: the promotion write is denied.
        var outcome = await new PromotionPipeline(Staging(), RealScanner(), Clean(promoter: _reader)).RunAsync(pinned, _ct);

        Assert.Equal(FailureCode.PromotionFailed, outcome.Failure);
        Assert.Null(outcome.Value);
        Assert.Equal(0, await CleanObjectsUnder(workspace));
    }

    [Fact]
    public async Task Diagnostics_never_contain_keys_versions_urls_credentials_or_content()
    {
        var workspace = Guid.NewGuid();
        var grant = Staging().CreateUploadGrant(workspace, TimeSpan.FromMinutes(5));
        var payload = Payloads.Clean("diagnostics-secret-marker");
        await UploadAsync(grant, payload);
        var pinned = (await Staging().PinAsync(grant.Key, _ct)).Value!;

        var outcomes = new List<string>
        {
            (await new PromotionPipeline(Staging(), new ClamdScanner(new ClamdOptions("127.0.0.1", 9, TimeSpan.FromSeconds(1))), Clean()).RunAsync(pinned, _ct)).ToString(),
            (await new PromotionPipeline(Staging(), RealScanner(), Clean(promoter: _reader)).RunAsync(pinned, _ct)).ToString(),
            (await Staging().ReadExactAsync(pinned with { Sha256 = Payloads.Sha256([0]) }, _ct)).ToString(),
            (await Staging().ReadExactAsync(pinned with { VersionId = "" }, _ct)).ToString(),
            grant.ToString(),
            pinned.ToString(),
        };

        var forbidden = new[]
        {
            grant.Key.Value, pinned.VersionId, workspace.ToString("N"), grant.Url.Query, "X-Amz", storage.ServiceUrl,
            storage.UploadSigner.AccessKey, storage.UploadSigner.SecretKey, storage.ScanReader.AccessKey, "diagnostics-secret-marker",
        };
        foreach (var text in outcomes)
        {
            foreach (var secret in forbidden)
            {
                Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>Records the digest of every byte sequence handed to the real scanner.</summary>
    private sealed class RecordingScanner(IMalwareScanner inner) : IMalwareScanner
    {
        public List<string> ScannedSha256 { get; } = [];

        public Task<ScanResult> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            ScannedSha256.Add(Payloads.Sha256(content.Span));
            return inner.ScanAsync(content, cancellationToken);
        }
    }
}
