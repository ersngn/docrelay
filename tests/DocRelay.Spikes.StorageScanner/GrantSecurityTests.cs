using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageScanner.Fixtures;
using DocRelay.Spikes.StorageScanner.Spike;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>
/// D01-T02 signed grant expiry and tampering, for upload (bound PUT) and download (version-pinned GET) grants,
/// against the real provider. Expiry is provider-enforced; it is NOT revocation: an issued grant stays usable
/// until it expires, whatever the application does in the meantime (SAD §07: 1-5 min download grants).
/// </summary>
public sealed class GrantSecurityTests(SeaweedFsFixture storage) : IAsyncLifetime
{
    private const string S = SeaweedFsFixture.StagingBucket;
    private const string C = SeaweedFsFixture.CleanBucket;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly AmazonS3Client _admin = storage.Client(storage.Admin);
    private readonly AmazonS3Client _signer = storage.Client(storage.UploadSigner);
    private readonly AmazonS3Client _downloadSigner = storage.Client(storage.DownloadSigner);
    private readonly HttpClient _http = new();
    private CleanObject _clean = null!;
    private string _otherCleanVersion = "";
    private readonly byte[] _cleanBytes = Payloads.Clean("grant-security-clean");

    public async ValueTask InitializeAsync()
    {
        var key = ObjectKey.NewFor(Guid.NewGuid());
        var version = (await _admin.PutObjectAsync(new PutObjectRequest { BucketName = C, Key = key.Value, InputStream = new MemoryStream(_cleanBytes) }, _ct)).VersionId;
        _otherCleanVersion = (await _admin.PutObjectAsync(new PutObjectRequest { BucketName = C, Key = key.Value, ContentBody = "a later version" }, _ct)).VersionId;
        _clean = new CleanObject(key, version, _cleanBytes.LongLength, Payloads.Sha256(_cleanBytes));
    }

    public ValueTask DisposeAsync()
    {
        _admin.Dispose();
        _signer.Dispose();
        _downloadSigner.Dispose();
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private StagingStore Staging(IAmazonS3? signer = null) => new(signer ?? _signer, _signer, S, storage.ServiceUrl);

    private CleanStore Clean(IAmazonS3? downloadSigner = null) => new(_admin, downloadSigner ?? _downloadSigner, C, storage.ServiceUrl);

    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string url, UploadGrant? grant = null, byte[]? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
        }
        foreach (var (name, value) in grant?.RequiredHeaders ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
        using var response = await _http.SendAsync(request, _ct);
        return response.StatusCode;
    }

    private (UploadGrant Grant, byte[] Payload) BoundGrant(string label, TimeSpan? lifetime = null)
    {
        var payload = Payloads.Clean(label);
        return (Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), lifetime ?? TimeSpan.FromMinutes(5)).Value!, payload);
    }

    /// <summary>Waits until the provider rejects the grant: bounded retries, no fixed sleep-and-hope.</summary>
    private async Task<HttpStatusCode> AfterExpiryAsync(DateTimeOffset expiresAt, Func<Task<HttpStatusCode>> attempt)
    {
        var wait = expiresAt - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1);
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, _ct);
        }
        var status = await attempt();
        for (var i = 0; i < 5 && status != HttpStatusCode.Forbidden; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), _ct);
            status = await attempt();
        }
        return status;
    }

    // ---------------------------------------------------------------- lifetime bounds (before signing)

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(15 * 60 + 1)]
    public void Upload_grant_lifetimes_outside_0_to_15_minutes_are_rejected_before_signing(int seconds)
    {
        var (signer, recorder) = S3Interceptor.Wrap(target: null);
        var payload = Payloads.Clean("lifetime");
        Assert.Throws<ArgumentOutOfRangeException>(() => Staging(signer).CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromSeconds(seconds)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Staging(signer).CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromSeconds(seconds)));
        Assert.Empty(recorder.Calls);
        // POST policies are signed locally (no IAmazonS3 call), so only the throw itself is evidence here.
        Assert.Throws<ArgumentOutOfRangeException>(() => Staging(signer).CreatePostUploadGrant(Guid.NewGuid(), new Amazon.Runtime.BasicAWSCredentials("SYN", "SYN"), TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(5 * 60 + 1)]
    public void Download_grant_lifetimes_outside_0_to_5_minutes_are_rejected_before_signing(int seconds)
    {
        var (signer, recorder) = S3Interceptor.Wrap(target: null);
        Assert.Throws<ArgumentOutOfRangeException>(() => Clean(signer).CreateDownloadGrant(_clean, TimeSpan.FromSeconds(seconds)));
        Assert.Empty(recorder.Calls);
    }

    [Fact]
    public void The_maximum_lifetimes_themselves_are_accepted()
    {
        var payload = Payloads.Clean("max-lifetime");
        Assert.True(Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(15)).IsSuccess);
        Assert.True(Clean().CreateDownloadGrant(_clean, TimeSpan.FromMinutes(5)).IsSuccess);
    }

    // ---------------------------------------------------------------- expiry (provider-enforced)

    [Fact]
    public async Task An_upload_grant_works_before_expiry_and_is_rejected_after_it()
    {
        var (valid, payload) = BoundGrant("expiry-valid");
        Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Put, valid.Url.ToString(), valid, payload));

        var (shortLived, shortPayload) = BoundGrant("expiry-short", TimeSpan.FromSeconds(1));
        var status = await AfterExpiryAsync(shortLived.ExpiresAt, () => SendAsync(HttpMethod.Put, shortLived.Url.ToString(), shortLived, shortPayload));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        var versions = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = S, Prefix = shortLived.Key.Value }, _ct);
        Assert.Empty(versions.Versions ?? []);
    }

    [Fact]
    public async Task A_download_grant_works_before_expiry_and_is_rejected_after_it()
    {
        var url = Clean().CreateDownloadGrant(_clean, TimeSpan.FromMinutes(1)).Value!.ToString();
        Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Get, url));

        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(1);
        var shortUrl = Clean().CreateDownloadGrant(_clean, TimeSpan.FromSeconds(1)).Value!.ToString();
        Assert.Equal(HttpStatusCode.Forbidden, await AfterExpiryAsync(expiresAt, () => SendAsync(HttpMethod.Get, shortUrl)));
    }

    // ---------------------------------------------------------------- upload grant tampering

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("DELETE")]
    [InlineData("POST")]
    public async Task An_upload_grant_cannot_be_used_with_another_method(string method)
    {
        var (grant, payload) = BoundGrant("method-" + method);
        Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Put, grant.Url.ToString(), grant, payload));

        var status = await SendAsync(new HttpMethod(method), grant.Url.ToString());

        Assert.True(status is HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed, $"{method}: {(int)status}");
        var versions = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = S, Prefix = grant.Key.Value }, _ct);
        Assert.Single(versions.Versions); // nothing deleted or added
    }

    public static TheoryData<string> UploadTampering() =>
    [
        "key", "bucket", "signature", "expires", "date", "credential", "signed-headers",
    ];

    [Theory]
    [MemberData(nameof(UploadTampering))]
    public async Task A_tampered_upload_grant_is_rejected_and_stores_nothing(string field)
    {
        var (grant, payload) = BoundGrant("tamper-" + field);
        var url = Tamper(grant.Url.ToString(), field, grant.Key.Value, S, C);
        Assert.True(url != grant.Url.ToString(), "the tampering changed nothing");

        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Put, url, grant, payload));
        // Neither the original nor the tampered destination received anything.
        var versions = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = S, Prefix = grant.Key.Value[..^4] }, _ct);
        Assert.Empty(versions.Versions ?? []);
        var clean = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = C, Prefix = grant.Key.Value }, _ct);
        Assert.Empty(clean.Versions ?? []);
    }

    // ---------------------------------------------------------------- download grant tampering

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("POST")]
    public async Task A_download_grant_cannot_be_used_with_another_method(string method)
    {
        var url = Clean().CreateDownloadGrant(_clean, TimeSpan.FromMinutes(1)).Value!.ToString();
        var status = await SendAsync(new HttpMethod(method), url, body: method == "DELETE" ? null : [1]);
        Assert.True(status is HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed, $"{method}: {(int)status}");
        using var still = await _admin.GetObjectAsync(new GetObjectRequest { BucketName = C, Key = _clean.Key.Value, VersionId = _clean.VersionId }, _ct);
        Assert.Equal(HttpStatusCode.OK, still.HttpStatusCode);
    }

    [Theory]
    [InlineData("remove-version")]
    [InlineData("other-version")]
    [InlineData("key")]
    [InlineData("bucket")]
    [InlineData("signature")]
    [InlineData("expires")]
    [InlineData("response-content-disposition")]
    public async Task A_tampered_download_grant_is_rejected(string field)
    {
        var url = Clean().CreateDownloadGrant(_clean, TimeSpan.FromMinutes(1)).Value!.ToString();
        var tampered = field switch
        {
            "remove-version" => RemoveParameter(url, "versionId"),
            "other-version" => url.Replace($"versionId={_clean.VersionId}", $"versionId={_otherCleanVersion}", StringComparison.Ordinal),
            "response-content-disposition" => url.Replace("response-content-disposition=attachment", "response-content-disposition=inline", StringComparison.Ordinal),
            _ => Tamper(url, field, _clean.Key.Value, C, S),
        };
        Assert.True(url != tampered, "the tampering changed nothing"); // never print grant URLs

        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Get, tampered));
    }

    // ---------------------------------------------------------------- signature binding independent of IAM (review M2)

    /// <summary>
    /// The grants above are signed by least-privilege identities, so a 403 could come from IAM instead of the
    /// signature. Here the signer (fixture admin) holds EVERY permission on both buckets: only the SigV4 method,
    /// bucket and key binding can cause the rejection.
    /// </summary>
    [Theory]
    [InlineData("PUT", "GET")]
    [InlineData("PUT", "DELETE")]
    [InlineData("GET", "PUT")]
    [InlineData("GET", "DELETE")]
    public async Task A_grant_signed_with_full_permissions_is_still_bound_to_its_method(string signedFor, string usedWith)
    {
        var key = ObjectKey.NewFor(Guid.NewGuid());
        var version = (await _admin.PutObjectAsync(new PutObjectRequest { BucketName = S, Key = key.Value, ContentBody = "synthetic" }, _ct)).VersionId;
        var url = _admin.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = S, Key = key.Value, Verb = signedFor == "PUT" ? HttpVerb.PUT : HttpVerb.GET, Expires = DateTime.UtcNow.AddMinutes(2), Protocol = Protocol.HTTP });

        var status = await SendAsync(new HttpMethod(usedWith), url, body: usedWith == "PUT" ? [1] : null);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        var versions = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = S, Prefix = key.Value }, _ct);
        Assert.Equal([version], versions.Versions.Where(v => !v.IsDeleteMarker.GetValueOrDefault()).Select(v => v.VersionId));
        Assert.DoesNotContain(versions.Versions, v => v.IsDeleteMarker.GetValueOrDefault());
    }

    [Fact]
    public async Task A_grant_signed_with_full_permissions_is_still_bound_to_its_bucket_and_key()
    {
        var key = ObjectKey.NewFor(Guid.NewGuid());
        var url = _admin.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = S, Key = key.Value, Verb = HttpVerb.PUT, Expires = DateTime.UtcNow.AddMinutes(2), Protocol = Protocol.HTTP });

        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Put, url.Replace($"/{S}/", $"/{C}/", StringComparison.Ordinal), body: [1]));
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Put, url.Replace(key.Value, key.Value[..^4] + "beef", StringComparison.Ordinal), body: [1]));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Put, url, body: [1])); // positive control
        var clean = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = C, Prefix = key.Value }, _ct);
        Assert.Empty(clean.Versions ?? []);
    }

    // ---------------------------------------------------------------- helpers

    private string Tamper(string url, string field, string key, string bucket, string otherBucket) => field switch
    {
        "key" => url.Replace(key, key[..^4] + "beef", StringComparison.Ordinal),
        "bucket" => url.Replace($"/{bucket}/", $"/{otherBucket}/", StringComparison.Ordinal),
        "signature" => ReplaceParameter(url, "X-Amz-Signature", v => new string('0', v.Length)),
        "expires" => ReplaceParameter(url, "X-Amz-Expires", _ => "604800"),
        "date" => ReplaceParameter(url, "X-Amz-Date", v => (int.Parse(v[..4], System.Globalization.CultureInfo.InvariantCulture) + 1) + v[4..]),
        "credential" => ReplaceParameter(url, "X-Amz-Credential", v => Uri.EscapeDataString(storage.ScanReader.AccessKey) + v[v.IndexOf("%2F", StringComparison.Ordinal)..]),
        "signed-headers" => ReplaceParameter(url, "X-Amz-SignedHeaders", _ => "host"),
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private static string ReplaceParameter(string url, string name, Func<string, string> change)
    {
        var start = url.IndexOf(name + "=", StringComparison.Ordinal) + name.Length + 1;
        Assert.True(start > name.Length, $"{name} missing");
        var end = url.IndexOf('&', start);
        end = end < 0 ? url.Length : end;
        return url[..start] + change(url[start..end]) + url[end..];
    }

    private static string RemoveParameter(string url, string name)
    {
        var start = url.IndexOf(name + "=", StringComparison.Ordinal);
        Assert.True(start > 0, $"{name} missing");
        var end = url.IndexOf('&', start);
        return end < 0 ? url[..(start - 1)] : url[..start] + url[(end + 1)..];
    }
}
