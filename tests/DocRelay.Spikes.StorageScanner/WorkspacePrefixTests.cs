using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageScanner.Fixtures;
using DocRelay.Spikes.StorageScanner.Spike;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>
/// D01-T02 workspace-prefix isolation, real provider. Three different things are tested separately:
/// <list type="number">
/// <item><b>Storage credential scope</b>: SeaweedFS identities scoped to <c>staging/ws/{A}/*</c>.</item>
/// <item><b>Signed grant binding</b>: a grant authorizes exactly one method + bucket + key (+ version).</item>
/// <item><b>Application tenant authorization</b>: NOT tested here and NOT provided by key prefixes; it is D02
/// (upload) and D04 (download) work against persisted membership state.</item>
/// </list>
/// </summary>
public sealed class WorkspacePrefixTests(SeaweedFsFixture storage) : IAsyncLifetime
{
    private const string S = SeaweedFsFixture.StagingBucket;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly AmazonS3Client _admin = storage.Client(storage.Admin);
    private readonly HttpClient _http = new();
    private string _aKey = "";
    private string _aVersion = "";
    private string _bKey = "";
    private string _bVersion = "";

    private static string A => SeaweedFsFixture.PrefixOf(SeaweedFsFixture.WorkspaceA);

    private static string B => SeaweedFsFixture.PrefixOf(SeaweedFsFixture.WorkspaceB);

    public async ValueTask InitializeAsync()
    {
        _aKey = A + Guid.NewGuid().ToString("N");
        _bKey = B + Guid.NewGuid().ToString("N");
        _aVersion = (await _admin.PutObjectAsync(new PutObjectRequest { BucketName = S, Key = _aKey, ContentBody = "synthetic-A" }, _ct)).VersionId;
        _bVersion = (await _admin.PutObjectAsync(new PutObjectRequest { BucketName = S, Key = _bKey, ContentBody = "synthetic-B" }, _ct)).VersionId;
    }

    public ValueTask DisposeAsync()
    {
        _admin.Dispose();
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private static async Task<HttpStatusCode> StatusOf(Func<Task<AmazonWebServiceResponse>> call)
    {
        try
        {
            var response = await call();
            if (response is GetObjectResponse get)
            {
                await using (get.ResponseStream)
                {
                    await get.ResponseStream.CopyToAsync(Stream.Null);
                }
            }
            return response.HttpStatusCode;
        }
        catch (AmazonS3Exception ex)
        {
            return ex.StatusCode;
        }
    }

    // ---------------------------------------------------------------- 1. storage credential scope

    [Fact]
    public async Task A_scoped_reader_reads_A_but_not_B_objects_or_versions()
    {
        using var reader = storage.Client(storage.WorkspaceAReader);
        Assert.Equal(HttpStatusCode.OK, await StatusOf(async () => await reader.GetObjectAsync(new GetObjectRequest { BucketName = S, Key = _aKey, VersionId = _aVersion }, _ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(async () => await reader.GetObjectAsync(new GetObjectRequest { BucketName = S, Key = _bKey, VersionId = _bVersion }, _ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(async () => await reader.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = S, Key = _bKey, VersionId = _bVersion }, _ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(async () => await reader.GetObjectAsync(new GetObjectRequest { BucketName = S, Key = _bKey }, _ct)));
    }

    [Fact]
    public async Task A_scoped_writer_writes_A_but_not_B_keys_and_cannot_delete_B_versions()
    {
        using var writer = storage.Client(storage.WorkspaceAWriter);
        Assert.Equal(HttpStatusCode.OK, await StatusOf(async () => await writer.PutObjectAsync(new PutObjectRequest { BucketName = S, Key = A + Guid.NewGuid().ToString("N"), ContentBody = "synthetic" }, _ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(async () => await writer.PutObjectAsync(new PutObjectRequest { BucketName = S, Key = _bKey, ContentBody = "overwrite" }, _ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(async () => await writer.DeleteObjectAsync(new DeleteObjectRequest { BucketName = S, Key = _bKey, VersionId = _bVersion }, _ct)));
        // Even inside its own prefix the writer cannot delete (fixture deny-delete policy).
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(async () => await writer.DeleteObjectAsync(new DeleteObjectRequest { BucketName = S, Key = _aKey, VersionId = _aVersion }, _ct)));
        var versions = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = S, Prefix = _bKey }, _ct);
        Assert.Single(versions.Versions); // B untouched
    }

    [Fact]
    public async Task A_scoped_lister_lists_A_only_and_cannot_list_the_whole_bucket_or_B_versions()
    {
        using var lister = storage.Client(storage.WorkspaceALister);
        var listA = await lister.ListObjectsV2Async(new ListObjectsV2Request { BucketName = S, Prefix = A, MaxKeys = 1000 }, _ct);
        Assert.Contains(listA.S3Objects, o => o.Key == _aKey); // not vacuous: A's object is listed
        Assert.All(listA.S3Objects, o => Assert.StartsWith(A, o.Key, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(async () => await lister.ListObjectsV2Async(new ListObjectsV2Request { BucketName = S, Prefix = B }, _ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(async () => await lister.ListObjectsV2Async(new ListObjectsV2Request { BucketName = S }, _ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(async () => await lister.ListVersionsAsync(new ListVersionsRequest { BucketName = S, Prefix = B }, _ct)));
    }

    /// <summary>
    /// Security review L5: key normalisation must not move a write out of the A scope. Whatever status the
    /// provider returns, nothing may appear outside ws/{A}/ (checked against the real bucket contents).
    /// </summary>
    [Theory]
    [InlineData("../{B}x-dotdot")]
    [InlineData("%2e%2e/{B}x-encoded")]
    [InlineData("..%2F{B}x-slash")]
    [InlineData("/../{B}x-double")]
    [InlineData("./../{B}x-dot")]
    public async Task Key_traversal_through_an_A_scoped_writer_never_lands_outside_A(string suffix)
    {
        using var writer = storage.Client(storage.WorkspaceAWriter);
        var marker = Guid.NewGuid().ToString("N");
        var key = A + suffix.Replace("{B}", SeaweedFsFixture.PrefixOf(SeaweedFsFixture.WorkspaceB) + marker, StringComparison.Ordinal);

        await StatusOf(async () => await writer.PutObjectAsync(new PutObjectRequest { BucketName = S, Key = key, ContentBody = "traversal" }, _ct));

        var everything = await _admin.ListObjectsV2Async(new ListObjectsV2Request { BucketName = S, Prefix = "ws/", MaxKeys = 1000 }, _ct);
        var landed = everything.S3Objects.Where(o => o.Key.Contains(marker, StringComparison.Ordinal)).Select(o => o.Key).ToList();
        Assert.All(landed, k => Assert.StartsWith(A, k, StringComparison.Ordinal));
        Assert.DoesNotContain(landed, k => k.StartsWith(SeaweedFsFixture.PrefixOf(SeaweedFsFixture.WorkspaceB), StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- 2. signed grant binding

    [Fact]
    public async Task A_grant_signed_by_an_A_scoped_credential_cannot_write_into_B()
    {
        using var writer = storage.Client(storage.WorkspaceAWriter);
        var url = writer.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = S, Key = B + Guid.NewGuid().ToString("N"), Verb = HttpVerb.PUT, Expires = DateTime.UtcNow.AddMinutes(2), Protocol = Protocol.HTTP });
        using var content = new ByteArrayContent([1]);
        using var response = await _http.PutAsync(url, content, _ct);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_grant_for_workspace_A_altered_to_target_workspace_B_is_rejected()
    {
        using var signer = storage.Client(storage.UploadSigner);
        var grant = new StagingStore(signer, signer, S, storage.ServiceUrl).CreateUploadGrant(SeaweedFsFixture.WorkspaceA, TimeSpan.FromMinutes(2));
        var altered = grant.Url.ToString().Replace(SeaweedFsFixture.WorkspaceA.ToString("N"), SeaweedFsFixture.WorkspaceB.ToString("N"), StringComparison.Ordinal);
        Assert.True(altered != grant.Url.ToString(), "the alteration changed nothing"); // never print grant URLs

        using var content = new ByteArrayContent([1]);
        using var response = await _http.PutAsync(altered, content, _ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var underB = await _admin.ListObjectsV2Async(new ListObjectsV2Request { BucketName = S, Prefix = grant.Key.Value.Replace(SeaweedFsFixture.WorkspaceA.ToString("N"), SeaweedFsFixture.WorkspaceB.ToString("N"), StringComparison.Ordinal) }, _ct);
        Assert.Equal(0, underB.KeyCount ?? 0);
    }

    [Fact]
    public async Task Wrong_key_and_version_combinations_fail_closed()
    {
        using var reader = storage.Client(storage.ScanReader);
        var staging = new StagingStore(reader, reader, S, storage.ServiceUrl);
        var pinnedA = new PinnedObject(new ObjectKey(SeaweedFsFixture.WorkspaceA, _aKey), _aVersion, "synthetic-A".Length, Payloads.Sha256("synthetic-A"u8));

        Assert.True((await staging.ReadExactAsync(pinnedA, _ct)).IsSuccess);
        // B's key with A's version, A's key with B's version: never resolve, never fall back to latest.
        Assert.Equal(FailureCode.VersionNotFound, (await staging.ReadExactAsync(pinnedA with { Key = new ObjectKey(SeaweedFsFixture.WorkspaceB, _bKey) }, _ct)).Failure);
        Assert.Equal(FailureCode.VersionNotFound, (await staging.ReadExactAsync(pinnedA with { VersionId = _bVersion }, _ct)).Failure);
    }

    // ---------------------------------------------------------------- 3. what prefixes do NOT provide

    /// <summary>
    /// A credential that is scoped to the whole bucket (as the spike's shared runtime identities are) reads any
    /// workspace prefix. Prefix scoping only helps if credentials are minted per workspace; the application must
    /// still authorize the tenant before it signs anything (D02/D04).
    /// </summary>
    [Fact]
    public async Task A_bucket_wide_credential_is_not_restricted_by_workspace_prefixes()
    {
        using var reader = storage.Client(storage.ScanReader);
        Assert.Equal(HttpStatusCode.OK, await StatusOf(async () => await reader.GetObjectAsync(new GetObjectRequest { BucketName = S, Key = _aKey, VersionId = _aVersion }, _ct)));
        Assert.Equal(HttpStatusCode.OK, await StatusOf(async () => await reader.GetObjectAsync(new GetObjectRequest { BucketName = S, Key = _bKey, VersionId = _bVersion }, _ct)));
    }
}
