using System.Net;
using System.Reflection;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageScanner.Fixtures;
using DocRelay.Spikes.StorageScanner.Spike;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>
/// PR #17 review hardening (CR-01..CR-03). Kinds of evidence are kept apart:
/// <list type="bullet">
/// <item>"real": SeaweedFS / ClamAV behaviour;</item>
/// <item>"injected": deterministic faults via <see cref="S3Interceptor"/> around a REAL client (the PUT really
/// happens, then verification is broken) or via <see cref="FakeClamd"/>.</item>
/// </list>
/// </summary>
public sealed class HardeningTests(SeaweedFsFixture storage) : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly AmazonS3Client _admin = storage.Client(storage.Admin);
    private readonly AmazonS3Client _promoter = storage.Client(storage.Promoter);
    private readonly AmazonS3Client _downloadSigner = storage.Client(storage.DownloadSigner);
    private readonly AmazonS3Client _signer = storage.Client(storage.UploadSigner);
    private readonly AmazonS3Client _reader = storage.Client(storage.ScanReader);

    public void Dispose()
    {
        foreach (var client in new[] { _admin, _promoter, _downloadSigner, _signer, _reader })
        {
            client.Dispose();
        }
    }

    private static ObjectKey Key() => ObjectKey.NewFor(Guid.NewGuid());

    private CleanStore Clean(IAmazonS3 promoter, IAmazonS3? downloadSigner = null) =>
        new(promoter, downloadSigner ?? _downloadSigner, SeaweedFsFixture.CleanBucket, storage.ServiceUrl);

    private async Task<int> PhysicalCleanVersionsUnder(Guid workspace)
    {
        var listed = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = SeaweedFsFixture.CleanBucket, Prefix = $"ws/{workspace:N}/" }, _ct);
        return listed.Versions?.Count ?? 0;
    }

    /// <summary>A verdict for synthetic bytes (scan result asserted Clean by construction: see CR-04 note).</summary>
    private static (CleanVerdict Verdict, byte[] Bytes, Guid Workspace) VerdictFor(string label)
    {
        var bytes = Payloads.Clean(label);
        var workspace = Guid.NewGuid();
        var pinned = new PinnedObject(ObjectKey.NewFor(workspace), "pinned-version", bytes.LongLength, Payloads.Sha256(bytes));
        return (CleanVerdict.For(pinned, bytes, ScanResult.Clean())!, bytes, workspace);
    }

    /// <summary>
    /// Allow-list: the promoter may only PUT and GET by a request object carrying a concrete VersionId. Any other
    /// SDK method (string overloads, presigning, metadata, ...) fails the test. At least one versioned read must
    /// have happened, so the check cannot pass vacuously.
    /// </summary>
    private static void AssertEveryReadWasVersioned(S3Interceptor interceptor)
    {
        var reads = 0;
        foreach (var (method, request) in interceptor.Calls)
        {
            switch (method, request)
            {
                case (nameof(IAmazonS3.PutObjectAsync), PutObjectRequest):
                    break;
                case (nameof(IAmazonS3.GetObjectAsync), GetObjectRequest get):
                    Assert.False(string.IsNullOrWhiteSpace(get.VersionId) || get.VersionId == "null", "GET without a concrete VersionId");
                    reads++;
                    break;
                default:
                    Assert.Fail($"Unexpected S3 call: {method}");
                    break;
            }
        }
        Assert.True(reads > 0, "no versioned read-back happened");
    }

    // ------------------------------------------------------------------ CR-01 (injected: no SDK target)

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("null")]
    public void A_download_grant_is_never_signed_for_a_non_concrete_version(string? versionId)
    {
        var (signer, recorder) = S3Interceptor.Wrap(target: null);
        var clean = new CleanObject(Key(), versionId!, 10, Payloads.Sha256([1]));

        var grant = Clean(_promoter, signer).CreateDownloadGrant(clean, TimeSpan.FromMinutes(1));

        Assert.Equal(FailureCode.VersionMissing, grant.Failure);
        Assert.Null(grant.Value);
        Assert.Empty(recorder.Calls); // the signing SDK was never invoked
    }

    // ------------------------------------------------------------------ CR-02 (real PUT, injected read-back faults)

    private static Func<MethodInfo, object?[]?, IAmazonS3?, object?> FailReadBack(Func<GetObjectRequest, Task<GetObjectResponse>> answer) =>
        (method, args, _) => method.Name == nameof(IAmazonS3.GetObjectAsync) && args?[0] is GetObjectRequest get ? answer(get) : null;

    [Fact]
    public async Task Put_succeeds_then_the_exact_version_read_back_fails_no_verified_clean_object()
    {
        var (verdict, bytes, workspace) = VerdictFor("readback-error");
        var (promoter, recorder) = S3Interceptor.Wrap(_promoter, FailReadBack(_ => Task.FromException<GetObjectResponse>(new AmazonS3Exception("injected") { StatusCode = HttpStatusCode.InternalServerError })));

        var outcome = await Clean(promoter).PromoteAsync(verdict, bytes, _ct);

        Assert.Equal(FailureCode.CleanVerificationFailed, outcome.Failure);
        Assert.Null(outcome.Value);
        // The bytes physically exist in the clean bucket but are NOT an authorized artifact: reconciliation (D03).
        Assert.Equal(1, await PhysicalCleanVersionsUnder(workspace));
        AssertEveryReadWasVersioned(recorder);
    }

    [Fact]
    public async Task Put_succeeds_then_read_back_returns_other_bytes_no_verified_clean_object()
    {
        var (verdict, bytes, workspace) = VerdictFor("readback-tampered");
        var (promoter, recorder) = S3Interceptor.Wrap(_promoter, FailReadBack(get => Task.FromResult(new GetObjectResponse
        {
            VersionId = get.VersionId,
            ResponseStream = new MemoryStream(Payloads.Clean("not-the-scanned-bytes")),
        })));

        var outcome = await Clean(promoter).PromoteAsync(verdict, bytes, _ct);

        Assert.Equal(FailureCode.CleanVerificationFailed, outcome.Failure);
        Assert.Null(outcome.Value);
        Assert.Equal(1, await PhysicalCleanVersionsUnder(workspace));
        AssertEveryReadWasVersioned(recorder);
    }

    [Theory]
    [InlineData("a-different-version")]
    [InlineData(null)]
    public async Task Put_succeeds_then_read_back_reports_another_or_no_version_no_verified_clean_object(string? returnedVersion)
    {
        var (verdict, bytes, workspace) = VerdictFor("readback-version");
        var (promoter, recorder) = S3Interceptor.Wrap(_promoter, FailReadBack(_ => Task.FromResult(new GetObjectResponse
        {
            VersionId = returnedVersion,
            ResponseStream = new MemoryStream(bytes),
        })));

        var outcome = await Clean(promoter).PromoteAsync(verdict, bytes, _ct);

        Assert.Equal(FailureCode.CleanVerificationFailed, outcome.Failure);
        Assert.Null(outcome.Value);
        Assert.Equal(1, await PhysicalCleanVersionsUnder(workspace));
        AssertEveryReadWasVersioned(recorder);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    public async Task Put_succeeds_but_reports_no_concrete_version_promotion_fails_without_any_read(string? putVersion)
    {
        var (verdict, bytes, workspace) = VerdictFor("put-no-version");
        var (promoter, recorder) = S3Interceptor.Wrap(_promoter, (method, args, target) =>
            method.Name == nameof(IAmazonS3.PutObjectAsync)
                ? ForwardThen<PutObjectResponse>(method, args, target!, response => response.VersionId = putVersion)
                : null);

        var outcome = await Clean(promoter).PromoteAsync(verdict, bytes, _ct);

        Assert.Equal(FailureCode.PromotionFailed, outcome.Failure);
        Assert.Null(outcome.Value);
        Assert.Equal(1, await PhysicalCleanVersionsUnder(workspace)); // written, but never authorized
        Assert.DoesNotContain(recorder.Calls, c => c.Method == nameof(IAmazonS3.GetObjectAsync)); // no unversioned read-back
    }

    /// <summary>Security re-review M1: unclassified failures in the read-back must not escape as exceptions.</summary>
    [Theory]
    [InlineData("null-stream")]
    [InlineData("invalid-operation")]
    [InlineData("null-reference")]
    public async Task Put_succeeds_then_an_unexpected_read_back_exception_still_returns_a_failure(string fault)
    {
        var (verdict, bytes, workspace) = VerdictFor("readback-unexpected-" + fault);
        var (promoter, recorder) = S3Interceptor.Wrap(_promoter, FailReadBack(get => fault switch
        {
            "null-stream" => Task.FromResult(new GetObjectResponse { VersionId = get.VersionId, ResponseStream = null }),
            "invalid-operation" => Task.FromException<GetObjectResponse>(new InvalidOperationException("injected")),
            _ => Task.FromException<GetObjectResponse>(new NullReferenceException("injected")),
        }));

        var outcome = await Clean(promoter).PromoteAsync(verdict, bytes, _ct);

        Assert.Equal(FailureCode.CleanVerificationFailed, outcome.Failure);
        Assert.Null(outcome.Value);
        Assert.Equal(1, await PhysicalCleanVersionsUnder(workspace));
        AssertEveryReadWasVersioned(recorder);
    }

    [Fact]
    public async Task An_ambiguous_timeout_during_verification_fails_closed()
    {
        var (verdict, bytes, workspace) = VerdictFor("readback-timeout");
        var (promoter, recorder) = S3Interceptor.Wrap(_promoter, FailReadBack(_ => Task.FromException<GetObjectResponse>(new TimeoutException("injected"))));

        var outcome = await Clean(promoter).PromoteAsync(verdict, bytes, _ct);

        Assert.Equal(FailureCode.CleanVerificationFailed, outcome.Failure);
        Assert.Null(outcome.Value);
        Assert.Equal(1, await PhysicalCleanVersionsUnder(workspace));
        AssertEveryReadWasVersioned(recorder);
    }

    [Fact]
    public async Task Caller_cancellation_during_verification_fails_closed()
    {
        var (verdict, bytes, _) = VerdictFor("readback-cancel");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var (promoter, _) = S3Interceptor.Wrap(_promoter, FailReadBack(_ =>
        {
            cts.Cancel();
            return Task.FromCanceled<GetObjectResponse>(cts.Token);
        }));

        var outcome = await Clean(promoter).PromoteAsync(verdict, bytes, cts.Token);

        // Fails closed. The spike does not distinguish shutdown from storage faults (retry accounting: D03).
        Assert.Equal(FailureCode.CleanVerificationFailed, outcome.Failure);
        Assert.Null(outcome.Value);
    }

    [Fact]
    public async Task Through_the_normal_pipeline_a_failed_verification_yields_nothing_to_sign_a_download_for()
    {
        var workspace = Guid.NewGuid();
        var staging = new StagingStore(_signer, _reader, SeaweedFsFixture.StagingBucket, storage.ServiceUrl);
        var payload = Payloads.Clean("pipeline-verification");
        var key = ObjectKey.NewFor(workspace);
        await _admin.PutObjectAsync(new PutObjectRequest { BucketName = SeaweedFsFixture.StagingBucket, Key = key.Value, InputStream = new MemoryStream(payload) }, _ct);
        var pinned = (await staging.PinAsync(key, _ct)).Value!;
        var (promoter, recorder) = S3Interceptor.Wrap(_promoter, FailReadBack(_ => Task.FromException<GetObjectResponse>(new IOException("injected"))));
        var acceptAll = new AcceptingScanner();

        var outcome = await new PromotionPipeline(staging, acceptAll, Clean(promoter)).RunAsync(pinned, _ct);

        // No CleanObject, so the normal flow has nothing to sign a download for (control flow, not a type guarantee).
        Assert.Equal(FailureCode.CleanVerificationFailed, outcome.Failure);
        Assert.Null(outcome.Value);
        AssertEveryReadWasVersioned(recorder);
    }

    private static Task<T> ForwardThen<T>(MethodInfo method, object?[]? args, IAmazonS3 target, Action<T> mutate)
        where T : class =>
        ((Task<T>)method.Invoke(target, args)!).ContinueWith(task =>
        {
            var result = task.GetAwaiter().GetResult();
            mutate(result);
            return result;
        }, TaskScheduler.Default);

    /// <summary>Injected scanner that reports Clean (the verification fault is what is under test here).</summary>
    private sealed class AcceptingScanner : IMalwareScanner
    {
        public Task<ScanResult> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => Task.FromResult(ScanResult.Clean());
    }

    // ------------------------------------------------------------------ CR-03 (canonical 25,000,000-byte bound)

    [Fact]
    public void The_spike_file_bound_is_the_canonical_api_limit()
    {
        Assert.Equal(25_000_000L, SpikeLimits.MaxFileBytes); // API_Specification.md: "Upload size 25,000,000 bytes"
        Assert.Equal(SpikeLimits.MaxFileBytes, new ClamdOptions("127.0.0.1", 3310, ClamdOptions.DefaultTimeout).MaxStreamBytes);
    }

    [Fact]
    public async Task Scanner_accepts_exactly_the_limit_and_rejects_limit_plus_one_without_connecting()
    {
        await using var atLimit = FakeClamd.Replying("stream: OK\0");
        var exact = await new ClamdScanner(new ClamdOptions("127.0.0.1", atLimit.Port, TimeSpan.FromSeconds(20))).ScanAsync(new byte[SpikeLimits.MaxFileBytes], _ct);
        Assert.Equal(ScanVerdict.Clean, exact.Verdict);
        Assert.Equal(1, atLimit.Connections);

        await using var overLimit = FakeClamd.Replying("stream: OK\0");
        var over = await new ClamdScanner(new ClamdOptions("127.0.0.1", overLimit.Port, TimeSpan.FromSeconds(20))).ScanAsync(new byte[SpikeLimits.MaxFileBytes + 1], _ct);
        Assert.Equal(FailureCode.TooLarge, over.Failure);
        Assert.Equal(0, overLimit.Connections);
    }

    [Fact]
    public async Task Staging_pins_exactly_the_limit_and_rejects_limit_plus_one()
    {
        var staging = new StagingStore(_signer, _reader, SeaweedFsFixture.StagingBucket, storage.ServiceUrl);
        var atLimit = ObjectKey.NewFor(Guid.NewGuid());
        var overLimit = ObjectKey.NewFor(Guid.NewGuid());
        await _admin.PutObjectAsync(new PutObjectRequest { BucketName = SeaweedFsFixture.StagingBucket, Key = atLimit.Value, InputStream = new MemoryStream(new byte[SpikeLimits.MaxFileBytes]) }, _ct);
        await _admin.PutObjectAsync(new PutObjectRequest { BucketName = SeaweedFsFixture.StagingBucket, Key = overLimit.Value, InputStream = new MemoryStream(new byte[SpikeLimits.MaxFileBytes + 1]) }, _ct);

        var pinned = await staging.PinAsync(atLimit, _ct);
        Assert.True(pinned.IsSuccess, pinned.Diagnostic);
        Assert.Equal(SpikeLimits.MaxFileBytes, pinned.Value!.Size);
        Assert.True((await staging.ReadExactAsync(pinned.Value, _ct)).IsSuccess);

        Assert.Equal(FailureCode.TooLarge, (await staging.PinAsync(overLimit, _ct)).Failure);
    }

    /// <summary>Security re-review M3: the bounded read enforces the limit itself, mid-chunk, not only HEAD.</summary>
    [Fact]
    public async Task The_bounded_read_accepts_exactly_the_limit_and_rejects_limit_plus_one_mid_chunk()
    {
        Assert.Equal(SpikeLimits.MaxFileBytes, (await StagingStore.ReadBoundedAsync(new TrickleStream(SpikeLimits.MaxFileBytes), SpikeLimits.MaxFileBytes, _ct))!.LongLength);
        Assert.Null(await StagingStore.ReadBoundedAsync(new TrickleStream(SpikeLimits.MaxFileBytes + 1), SpikeLimits.MaxFileBytes, _ct));
    }

    [Fact]
    public async Task A_provider_that_reports_the_limit_but_streams_more_is_rejected()
    {
        var (reader, recorder) = S3Interceptor.Wrap(target: null, (method, args, _) => method.Name switch
        {
            nameof(IAmazonS3.GetObjectMetadataAsync) => Task.FromResult(new GetObjectMetadataResponse { VersionId = "v1", ContentLength = SpikeLimits.MaxFileBytes }),
            nameof(IAmazonS3.GetObjectAsync) when args?[0] is GetObjectRequest get => Task.FromResult(new GetObjectResponse { VersionId = get.VersionId, ResponseStream = new TrickleStream(SpikeLimits.MaxFileBytes + 1) }),
            _ => null,
        });
        var staging = new StagingStore(_signer, reader, SeaweedFsFixture.StagingBucket, storage.ServiceUrl);

        var pinned = await staging.PinAsync(Key(), _ct);

        Assert.Equal(FailureCode.TooLarge, pinned.Failure);
        Assert.Contains(recorder.Calls, c => c.Request is GetObjectRequest { VersionId: "v1" });
    }

    /// <summary>A stream of zero bytes returned in odd-sized reads, so the limit falls inside a chunk.</summary>
    private sealed class TrickleStream(long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(Math.Min(count, 77_777), length - _position);
            Array.Clear(buffer, offset, n);
            _position += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_pin_claiming_limit_plus_one_bytes_is_rejected_before_any_request()
    {
        var (reader, recorder) = S3Interceptor.Wrap(target: null);
        var staging = new StagingStore(_signer, reader, SeaweedFsFixture.StagingBucket, storage.ServiceUrl);
        var pinned = new PinnedObject(Key(), "some-version", SpikeLimits.MaxFileBytes + 1, Payloads.Sha256([1]));

        var read = await staging.ReadExactAsync(pinned, _ct);

        Assert.Equal(FailureCode.TooLarge, read.Failure);
        Assert.Empty(recorder.Calls);
    }
}
