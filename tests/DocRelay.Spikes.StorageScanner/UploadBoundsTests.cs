using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageScanner.Fixtures;
using DocRelay.Spikes.StorageScanner.Spike;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>
/// D01-T02 provider-side upload size enforcement and checksum binding (real provider). The canonical bound is
/// <see cref="SpikeLimits.MaxFileBytes"/> (25,000,000 bytes). Every rejection is checked against the actual
/// storage side effect: a rejected upload leaves no object version behind. Rejection at finalize or scan time
/// does NOT count as provider-side enforcement.
/// </summary>
public sealed class UploadBoundsTests(SeaweedFsFixture storage) : IDisposable
{
    private const string S = SeaweedFsFixture.StagingBucket;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly AmazonS3Client _admin = storage.Client(storage.Admin);
    private readonly AmazonS3Client _signer = storage.Client(storage.UploadSigner);
    // Redirects are never followed: a provider redirect (success_action_redirect) is itself evidence to assert.
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false });

    public void Dispose()
    {
        _admin.Dispose();
        _signer.Dispose();
        _http.Dispose();
    }

    private StagingStore Staging(IAmazonS3? signer = null) => new(signer ?? _signer, _signer, S, storage.ServiceUrl);

    private BasicAWSCredentials SignerCredentials => new(storage.UploadSigner.AccessKey, storage.UploadSigner.SecretKey);

    private static string Sha256Base64(byte[] bytes) => Convert.ToBase64String(SHA256.HashData(bytes));

    private async Task<int> VersionsAt(ObjectKey key)
    {
        var listed = await _admin.ListVersionsAsync(new ListVersionsRequest { BucketName = S, Prefix = key.Value }, _ct);
        return listed.Versions?.Count(v => v.Key == key.Value && !v.IsDeleteMarker.GetValueOrDefault()) ?? 0;
    }

    private async Task<HttpStatusCode> PutAsync(UploadGrant grant, byte[] body, string? checksum = "declared", bool chunked = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, grant.Url)
        {
            Content = chunked ? new StreamContent(new NonSeekableStream(body)) : new ByteArrayContent(body),
        };
        foreach (var (name, value) in grant.RequiredHeaders)
        {
            if (checksum == "declared" || name != "x-amz-checksum-sha256")
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }
        if (checksum is not null and not "declared")
        {
            request.Headers.TryAddWithoutValidation("x-amz-checksum-sha256", checksum);
        }
        if (chunked)
        {
            request.Headers.TransferEncodingChunked = true;
        }
        using var response = await _http.SendAsync(request, _ct);
        return response.StatusCode;
    }

    private async Task<HttpStatusCode> PostAsync(PostUploadGrant grant, byte[] body, Action<Dictionary<string, string>>? tamper = null) =>
        (await PostWithResponseAsync(grant, body, tamper)).Status;

    private async Task<(HttpStatusCode Status, Uri? Location)> PostWithResponseAsync(PostUploadGrant grant, byte[] body, Action<Dictionary<string, string>>? tamper = null)
    {
        var fields = new Dictionary<string, string>(grant.Fields);
        tamper?.Invoke(fields);
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
        {
            form.Add(new StringContent(value), name);
        }
        form.Add(new ByteArrayContent(body), "file", "upload.bin"); // the file part must be the last field
        using var response = await _http.PostAsync(grant.Url, form, _ct);
        return (response.StatusCode, response.Headers.Location);
    }

    // ================================================================= bound PUT (signed Content-Length + checksum)

    [Fact]
    public async Task A_bound_put_grant_signs_the_exact_length_and_the_checksum()
    {
        var payload = Payloads.Clean("bound-put");
        var grant = Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(5)).Value!;

        var signedHeaders = System.Web.HttpUtility.ParseQueryString(grant.Url.Query)["X-Amz-SignedHeaders"];
        Assert.Equal("content-length;host;x-amz-checksum-sha256", signedHeaders);
        Assert.Equal(Sha256Base64(payload), grant.RequiredHeaders["x-amz-checksum-sha256"]);
        Assert.Equal(HttpStatusCode.OK, await PutAsync(grant, payload));

        // The stored bytes are exactly the declared bytes, and HEAD returns the stored SHA-256.
        using var get = await _admin.GetObjectAsync(new GetObjectRequest { BucketName = S, Key = grant.Key.Value }, _ct);
        using var buffer = new MemoryStream();
        await get.ResponseStream.CopyToAsync(buffer, _ct);
        Assert.Equal(payload, buffer.ToArray());
        var head = await _admin.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = S, Key = grant.Key.Value, ChecksumMode = ChecksumMode.ENABLED }, _ct);
        Assert.Equal(Sha256Base64(payload), head.ChecksumSHA256);
    }

    [Fact]
    public async Task A_bound_put_of_exactly_25_000_000_bytes_is_stored()
    {
        var payload = new byte[SpikeLimits.MaxFileBytes];
        var grant = Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(5)).Value!;

        Assert.Equal(HttpStatusCode.OK, await PutAsync(grant, payload));
        var head = await _admin.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = S, Key = grant.Key.Value }, _ct);
        Assert.Equal(SpikeLimits.MaxFileBytes, head.ContentLength);
    }

    [Theory]
    [InlineData(25_000_001L, FailureCode.TooLarge)]
    [InlineData(0L, FailureCode.EmptyObject)]
    [InlineData(-1L, FailureCode.EmptyObject)]
    public void A_bound_put_grant_is_never_signed_for_an_out_of_range_declared_size(long declaredSize, FailureCode expected)
    {
        var (signer, recorder) = S3Interceptor.Wrap(target: null);

        var grant = Staging(signer).CreateBoundUploadGrant(Guid.NewGuid(), declaredSize, Payloads.Sha256([1]), TimeSpan.FromMinutes(5));

        Assert.Equal(expected, grant.Failure);
        Assert.Empty(recorder.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-hex")]
    [InlineData("ABCDEF")]
    public void A_bound_put_grant_is_never_signed_for_a_malformed_digest(string digest)
    {
        var (signer, recorder) = S3Interceptor.Wrap(target: null);

        var grant = Staging(signer).CreateBoundUploadGrant(Guid.NewGuid(), 10, digest, TimeSpan.FromMinutes(5));

        Assert.Equal(FailureCode.InvalidDeclaration, grant.Failure);
        Assert.Empty(recorder.Calls);
    }

    [Theory]
    [InlineData(+1)]
    [InlineData(-1)]
    public async Task An_actual_length_different_from_the_declared_length_is_rejected_and_not_stored(int delta)
    {
        var payload = Payloads.Clean("declared-length");
        var grant = Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(5)).Value!;
        var actual = new byte[payload.Length + delta];

        // The DECLARED (signed) checksum header is sent unchanged, so only the signed Content-Length can cause a
        // 403 (a checksum/body mismatch alone would be 400 BadDigest; security review M1).
        var status = await PutAsync(grant, actual);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal(0, await VersionsAt(grant.Key));
    }

    [Fact]
    public async Task Different_bytes_of_the_declared_length_with_the_declared_checksum_are_rejected()
    {
        var payload = Payloads.Clean("checksum-A");
        var other = Payloads.Clean("checksum-B");
        var grant = Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(5)).Value!;

        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(grant, other)); // provider verifies body vs checksum
        Assert.Equal(0, await VersionsAt(grant.Key));
    }

    [Fact]
    public async Task A_replacement_or_missing_checksum_header_is_rejected()
    {
        var payload = Payloads.Clean("checksum-header");
        var other = Payloads.Clean("checksum-other");
        var grant = Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(5)).Value!;

        Assert.Equal(HttpStatusCode.Forbidden, await PutAsync(grant, other, checksum: Sha256Base64(other))); // header is signed
        Assert.Equal(HttpStatusCode.Forbidden, await PutAsync(grant, payload, checksum: null)); // signed header missing
        Assert.Equal(0, await VersionsAt(grant.Key));
    }

    [Fact]
    public async Task A_chunked_body_without_content_length_is_rejected_by_a_bound_grant()
    {
        var payload = Payloads.Clean("chunked");
        var grant = Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(5)).Value!;

        Assert.Equal(HttpStatusCode.Forbidden, await PutAsync(grant, payload, chunked: true));
        Assert.Equal(0, await VersionsAt(grant.Key));
    }

    [Fact]
    public async Task A_bound_put_grant_cannot_be_turned_into_a_multipart_upload()
    {
        var payload = Payloads.Clean("multipart");
        var grant = Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(5)).Value!;

        using var initiate = new HttpRequestMessage(HttpMethod.Post, grant.Url + "&uploads");
        using var response = await _http.SendAsync(initiate, _ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var uploads = await _admin.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = S, Prefix = grant.Key.Value }, _ct);
        Assert.Empty(uploads.MultipartUploads ?? []);
    }

    /// <summary>
    /// Why the bound grant exists (R1): the T01-style unbound PUT grant accepts ANY size, including a chunked body
    /// with no length at all. It must not be used for recipient uploads.
    /// </summary>
    [Fact]
    public async Task An_unbound_put_grant_accepts_an_oversized_chunked_body()
    {
        var grant = Staging().CreateUploadGrant(Guid.NewGuid(), TimeSpan.FromMinutes(5));
        var oversized = new byte[SpikeLimits.MaxFileBytes + 1];

        Assert.Equal(HttpStatusCode.OK, await PutAsync(grant, oversized, checksum: null, chunked: true));
        Assert.Equal(1, await VersionsAt(grant.Key));
    }

    // ================================================================= POST policy (content-length-range)

    [Fact]
    public async Task A_post_policy_always_carries_the_canonical_content_length_range_and_an_exact_key()
    {
        var grant = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromMinutes(5)).Value!;
        var policy = Encoding.UTF8.GetString(Convert.FromBase64String(grant.Fields["policy"]));

        Assert.Contains($"[\"content-length-range\",1,{SpikeLimits.MaxFileBytes.ToString(CultureInfo.InvariantCulture)}]", policy, StringComparison.Ordinal);
        Assert.Contains($"{{\"key\":\"{grant.Key.Value}\"}}", policy, StringComparison.Ordinal);
        Assert.Contains($"{{\"bucket\":\"{S}\"}}", policy, StringComparison.Ordinal);
        Assert.Equal(grant.Key.Value, grant.Fields["key"]);
        Assert.DoesNotContain(grant.Fields["policy"], grant.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_post_upload_within_the_range_is_stored()
    {
        var payload = Payloads.Clean("post-valid");
        var grant = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromMinutes(5)).Value!;

        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(grant, payload));
        Assert.Equal(1, await VersionsAt(grant.Key));
    }

    [Fact]
    public async Task A_post_upload_of_exactly_25_000_000_bytes_is_stored_and_25_000_001_is_rejected()
    {
        var atLimit = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromMinutes(5)).Value!;
        var overLimit = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromMinutes(5)).Value!;

        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(atLimit, new byte[SpikeLimits.MaxFileBytes]));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(overLimit, new byte[SpikeLimits.MaxFileBytes + 1]));

        Assert.Equal(1, await VersionsAt(atLimit.Key));
        Assert.Equal(0, await VersionsAt(overLimit.Key)); // rejected by the provider, not at finalize
    }

    [Fact]
    public async Task An_empty_post_upload_is_rejected_and_not_stored()
    {
        var grant = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromMinutes(5)).Value!;

        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(grant, []));
        Assert.Equal(0, await VersionsAt(grant.Key));
    }

    [Fact]
    public async Task A_tampered_or_missing_policy_or_key_is_rejected()
    {
        var payload = Payloads.Clean("post-tamper");
        var grant = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromMinutes(5)).Value!;
        string Raise(string policy) => Convert.ToBase64String(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Convert.FromBase64String(policy))
            .Replace($",{SpikeLimits.MaxFileBytes}]", $",{SpikeLimits.MaxFileBytes * 10}]", StringComparison.Ordinal)));

        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(grant, payload, f => f["policy"] = Raise(f["policy"])));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(grant, payload, f => f.Remove("policy")));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(grant, payload, f => f["x-amz-signature"] = new string('0', 64)));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(grant, payload, f => f["key"] = SeaweedFsFixture.PrefixOf(SeaweedFsFixture.WorkspaceB) + Guid.NewGuid().ToString("N")));
        Assert.Equal(0, await VersionsAt(grant.Key));
    }

    /// <summary>The bound depends on the signed policy: a policy without content-length-range accepts any size.</summary>
    [Fact]
    public async Task A_policy_without_a_size_condition_does_not_bound_the_upload()
    {
        var key = ObjectKey.NewFor(Guid.NewGuid());
        var policy = $$"""
        {"expiration":"{{DateTime.UtcNow.AddMinutes(5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)}}","conditions":[{"bucket":"{{S}}"},{"key":"{{key.Value}}"}]}
        """;
        var signed = Amazon.S3.Util.S3PostUploadSignedPolicy.GetSignedPolicy(policy, SignerCredentials, "us-east-1");
        var unbounded = new PostUploadGrant(key, new Uri($"{storage.ServiceUrl}/{S}"), new Dictionary<string, string>
        {
            ["key"] = key.Value, ["policy"] = signed.Policy, ["x-amz-algorithm"] = signed.Algorithm,
            ["x-amz-credential"] = signed.Credential, ["x-amz-date"] = signed.Date, ["x-amz-signature"] = signed.Signature,
        }, DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(unbounded, new byte[SpikeLimits.MaxFileBytes + 1]));
        Assert.Equal(1, await VersionsAt(key));
    }

    [Fact]
    public async Task A_checksum_bound_post_accepts_only_the_declared_bytes_and_stores_the_checksum()
    {
        var payload = Payloads.Clean("post-checksum-A");
        var other = Payloads.Clean("post-checksum-B");
        var grant = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromMinutes(5), Payloads.Sha256(payload)).Value!;

        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(grant, other)); // body != declared checksum
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(grant, payload, f => f["x-amz-checksum-sha256"] = Sha256Base64(other))); // field bound by policy
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(grant, payload, f => { f.Remove("x-amz-checksum-sha256"); f.Remove("x-amz-checksum-algorithm"); }));
        Assert.Equal(0, await VersionsAt(grant.Key));

        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(grant, payload));
        var head = await _admin.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = S, Key = grant.Key.Value, ChecksumMode = ChecksumMode.ENABLED }, _ct);
        Assert.Equal(Sha256Base64(payload), head.ChecksumSHA256);
        Assert.Equal(1, await VersionsAt(grant.Key));
    }

    [Fact]
    public void A_post_policy_carries_the_sigv4_conditions_and_a_bounded_expiry()
    {
        var grant = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromMinutes(5)).Value!;
        var policy = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(grant.Fields["policy"])).RootElement;
        var conditions = policy.GetProperty("conditions").EnumerateArray().Select(c => c.ToString()).ToList();

        foreach (var field in new[] { "x-amz-algorithm", "x-amz-credential", "x-amz-date" })
        {
            Assert.Contains(conditions, c => c.Contains($"\"{field}\"", StringComparison.Ordinal));
        }
        var expiration = DateTimeOffset.Parse(policy.GetProperty("expiration").GetString()!, CultureInfo.InvariantCulture);
        Assert.InRange(expiration, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5).AddSeconds(5));
    }

    [Fact]
    public async Task An_expired_post_policy_is_rejected_and_stores_nothing()
    {
        var grant = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromSeconds(1)).Value!;
        var wait = grant.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1.5);
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, _ct);
        }

        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(grant, Payloads.Clean("expired-post")));
        Assert.Equal(0, await VersionsAt(grant.Key));
    }

    /// <summary>
    /// Security review M3: form fields WITHOUT a policy condition. AWS rejects them; the desired behaviour is
    /// rejection. If the candidate accepts one, that is recorded as a gap, and the uploaded object must still not
    /// become anonymously readable or redirect anywhere.
    /// </summary>
    [Theory]
    [InlineData("acl", "public-read")]
    [InlineData("Content-Type", "text/html")]
    [InlineData("x-amz-meta-origin", "synthetic")]
    [InlineData("success_action_redirect", "https://evil.example/landing")]
    [InlineData("x-amz-website-redirect-location", "https://evil.example/")]
    [InlineData("x-amz-server-side-encryption-customer-algorithm", "AES256")]
    [InlineData("tagging", "<Tagging><TagSet><Tag><Key>k</Key><Value>v</Value></Tag></TagSet></Tagging>")]
    public async Task Post_fields_without_a_policy_condition(string field, string value)
    {
        var payload = Payloads.Clean("post-extra-" + field);
        var grant = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromMinutes(5)).Value!;

        var (status, location) = await PostWithResponseAsync(grant, payload, f => f[field] = value);

        var stored = await VersionsAt(grant.Key);
        TestContext.Current.SendDiagnosticMessage($"POST extra field {field}: {(int)status}, stored versions {stored}, redirect {location is not null}");
        if (AcceptedUnconditionedPostFields.Contains(field))
        {
            // GAP: accepted without a policy condition (stored). Recorded, never treated as desired.
            Assert.Equal(1, stored);
        }
        else
        {
            Assert.True(stored == 0 && (int)status is 400 or 403, $"{field}: status {(int)status}, stored {stored}");
        }
        if (field == "success_action_redirect")
        {
            // GAP: the storage host redirects the browser to the attacker-chosen URL (open redirect).
            Assert.Equal(HttpStatusCode.SeeOther, status);
            Assert.Equal("evil.example", location?.Host);
        }
        await AssertNotAnonymouslyReadableAsync(grant.Key);
    }

    /// <summary>
    /// Observed gap (R22, SeaweedFS 4.56): POST fields accepted although no policy condition covers them. All other
    /// tested fields (acl, x-amz-meta-*, website redirect, SSE-C) are rejected with 403, as desired.
    /// </summary>
    private static readonly HashSet<string> AcceptedUnconditionedPostFields = ["Content-Type", "tagging", "success_action_redirect"];

    /// <summary>Security review M3: headers a non-browser client adds to a bound PUT without them being signed.</summary>
    [Theory]
    [InlineData("x-amz-acl", "public-read")]
    [InlineData("x-amz-meta-origin", "synthetic")]
    [InlineData("x-amz-website-redirect-location", "https://evil.example/")]
    [InlineData("x-amz-tagging", "k=v")]
    [InlineData("x-amz-server-side-encryption-customer-algorithm", "AES256")]
    public async Task Unsigned_extra_headers_on_a_bound_put(string header, string value)
    {
        var payload = Payloads.Clean("put-extra-" + header);
        var grant = Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(5)).Value!;
        using var request = new HttpRequestMessage(HttpMethod.Put, grant.Url) { Content = new ByteArrayContent(payload) };
        request.Headers.TryAddWithoutValidation("x-amz-checksum-sha256", grant.RequiredHeaders["x-amz-checksum-sha256"]);
        request.Headers.TryAddWithoutValidation(header, value);

        using var response = await _http.SendAsync(request, _ct);

        var stored = await VersionsAt(grant.Key);
        TestContext.Current.SendDiagnosticMessage($"PUT extra header {header}: {(int)response.StatusCode}, stored versions {stored}");
        Assert.True(AcceptedUnsignedPutHeaders.Contains(header) ? stored == 1 : stored == 0, $"{header}: status {(int)response.StatusCode}, stored {stored}");
        await AssertNotAnonymouslyReadableAsync(grant.Key);
    }

    /// <summary>Unsigned headers accepted on a presigned PUT. Observed: none (all rejected with 403, as desired).</summary>
    private static readonly HashSet<string> AcceptedUnsignedPutHeaders = [];

    private async Task AssertNotAnonymouslyReadableAsync(ObjectKey key)
    {
        using var anonymous = await _http.GetAsync($"{storage.ServiceUrl}/{S}/{key.Value}", _ct);
        Assert.True(anonymous.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"anonymous GET after upload: {(int)anonymous.StatusCode}");
    }

    [Fact]
    public void A_post_grant_is_never_signed_for_a_malformed_digest()
    {
        var grant = Staging().CreatePostUploadGrant(Guid.NewGuid(), SignerCredentials, TimeSpan.FromMinutes(5), "not-a-digest");
        Assert.Equal(FailureCode.InvalidDeclaration, grant.Failure);
    }

    // ================================================================= HEAD / checksum permission semantics

    /// <summary>
    /// The provider has no HEAD-only permission: HEAD (with ChecksumMode) needs Read, and Read also allows GET.
    /// A future finalize identity that may HEAD can therefore also download unscanned bytes (R3, D02).
    /// </summary>
    [Fact]
    public async Task Head_with_checksum_needs_read_and_read_also_allows_get()
    {
        var payload = Payloads.Clean("head-semantics");
        var grant = Staging().CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(5)).Value!;
        Assert.Equal(HttpStatusCode.OK, await PutAsync(grant, payload));

        using var reader = storage.Client(storage.ScanReader);
        var head = await reader.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = S, Key = grant.Key.Value, ChecksumMode = ChecksumMode.ENABLED }, _ct);
        Assert.Equal(Sha256Base64(payload), head.ChecksumSHA256);
        using var get = await reader.GetObjectAsync(new GetObjectRequest { BucketName = S, Key = grant.Key.Value, VersionId = head.VersionId }, _ct);
        Assert.Equal(HttpStatusCode.OK, get.HttpStatusCode);

        var denied = await Assert.ThrowsAsync<AmazonS3Exception>(() => _signer.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = S, Key = grant.Key.Value }, _ct));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode); // the upload signer cannot even HEAD
    }

    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
