using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageScanner.Fixtures;
using DocRelay.Spikes.StorageScanner.Spike;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>
/// D01-T02 CORS in a REAL browser (Chromium via the repository's pinned Playwright) against the real provider.
/// Pages run at synthetic origins; grants are signed by the spike code; every scenario is judged by BOTH the
/// browser's view (blocked or readable, which headers were sent and exposed) AND the storage side effect (was
/// an object version actually written). CORS is not authorization: a request the browser refuses to expose may
/// still have reached storage and been authorized by its signature.
/// </summary>
public sealed class BrowserCorsTests(SeaweedFsFixture storage)
{
    private const string S = SeaweedFsFixture.StagingBucket;
    private const string C = SeaweedFsFixture.CleanBucket;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static CorsRun? _run;

    /// <summary>CORS-safelisted response headers a browser always exposes, plus the one header the rule exposes.</summary>
    private static readonly HashSet<string> ExposableHeaders =
        ["cache-control", "content-language", "content-length", "content-type", "expires", "last-modified", "pragma", "x-amz-version-id"];

    /// <summary>
    /// Application cookies (session + CSRF) on the SAME host as the storage endpoint (127.0.0.1; cookies ignore
    /// ports). This is the strongest leakage case: it models an app and storage that share a host or site
    /// (security review M7).
    /// </summary>
    private static readonly BrowserCookie[] Cookies =
    [
        new("dr_session", "synthetic-session-cookie", "127.0.0.1"),
        new("XSRF-TOKEN", "synthetic-csrf-token", "127.0.0.1"),
    ];

    private sealed record CorsRun(IReadOnlyDictionary<string, BrowserResult> Results, IReadOnlyDictionary<string, ObjectKey> Keys, IReadOnlyDictionary<string, byte[]> Payloads, IReadOnlyDictionary<string, string> Controls);

    private async Task<CorsRun> RunAsync()
    {
        await Gate.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            return _run ??= await BuildAndRunAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<CorsRun> BuildAndRunAsync(CancellationToken ct)
    {
        using var signer = storage.Client(storage.UploadSigner);
        using var admin = storage.Client(storage.Admin);
        using var downloadSigner = storage.Client(storage.DownloadSigner);
        var staging = new StagingStore(signer, signer, S, storage.ServiceUrl);
        var credentials = new BasicAWSCredentials(storage.UploadSigner.AccessKey, storage.UploadSigner.SecretKey);
        var keys = new Dictionary<string, ObjectKey>();
        var controls = new Dictionary<string, string>();
        var payloads = new Dictionary<string, byte[]>();
        var scenarios = new List<BrowserScenario>();

        BrowserScenario BoundPut(string id, string origin, IReadOnlyDictionary<string, string>? extraHeaders = null, string? credentialsMode = null, string method = "PUT")
        {
            var payload = Payloads.Clean(id);
            var grant = staging.CreateBoundUploadGrant(Guid.NewGuid(), payload.Length, Payloads.Sha256(payload), TimeSpan.FromMinutes(5)).Value!;
            keys[id] = grant.Key;
            payloads[id] = payload;
            var headers = new Dictionary<string, string>(grant.RequiredHeaders);
            foreach (var (k, v) in extraHeaders ?? new Dictionary<string, string>())
            {
                headers[k] = v;
            }
            // The client sends exactly the grant URL returned by the server; it never composes a destination.
            Assert.Equal(new Uri(storage.ServiceUrl).Authority, grant.Url.Authority);
            Assert.StartsWith($"/{S}/{grant.Key.Value}", Uri.UnescapeDataString(grant.Url.AbsolutePath), StringComparison.Ordinal);
            return new BrowserScenario(id, origin, grant.Url.ToString(), method, headers, credentialsMode, method == "PUT" ? Convert.ToBase64String(payload) : null, Cookies: Cookies);
        }

        BrowserScenario Post(string id, string origin)
        {
            var payload = Payloads.Clean(id);
            var grant = staging.CreatePostUploadGrant(Guid.NewGuid(), credentials, TimeSpan.FromMinutes(5), Payloads.Sha256(payload)).Value!;
            keys[id] = grant.Key;
            payloads[id] = payload;
            return new BrowserScenario(id, origin, grant.Url.ToString(), "POST", Form: grant.Fields.Select(f => new[] { f.Key, f.Value }).ToList(), FileBase64: Convert.ToBase64String(payload), Cookies: Cookies);
        }

        scenarios.Add(BoundPut("allowed-put", storage.AllowedOrigin));
        scenarios.Add(BoundPut("disallowed-put", storage.DisallowedOrigin));
        scenarios.Add(BoundPut("unlisted-header", storage.AllowedOrigin, new Dictionary<string, string> { ["x-docrelay-extra"] = "synthetic" }));
        scenarios.Add(BoundPut("authorization-header", storage.AllowedOrigin, new Dictionary<string, string> { ["authorization"] = "Bearer synthetic-app-token" }));
        scenarios.Add(BoundPut("csrf-header", storage.AllowedOrigin, new Dictionary<string, string> { ["x-csrf-token"] = "synthetic-csrf-token" }));
        scenarios.Add(BoundPut("credentials-include", storage.AllowedOrigin, credentialsMode: "include"));
        scenarios.Add(Post("allowed-post", storage.AllowedOrigin));
        scenarios.Add(Post("disallowed-post", storage.DisallowedOrigin));

        // DELETE through the browser with a URL that IS validly signed for DELETE by an identity allowed to delete
        // (fixture admin): only CORS can stop it. A positive control after the browser run proves the URL works.
        var deleteKey = ObjectKey.NewFor(Guid.NewGuid());
        var deleteVersion = (await admin.PutObjectAsync(new PutObjectRequest { BucketName = S, Key = deleteKey.Value, ContentBody = "synthetic" }, ct)).VersionId;
        keys["delete-method"] = deleteKey;
        var deleteUrl = admin.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = S, Key = deleteKey.Value, VersionId = deleteVersion, Verb = HttpVerb.DELETE, Expires = DateTime.UtcNow.AddMinutes(5), Protocol = Protocol.HTTP });
        scenarios.Add(new BrowserScenario("delete-method", storage.AllowedOrigin, deleteUrl, "DELETE", Cookies: Cookies));

        // A version-pinned clean download fetched cross-origin. Clean has a CORS rule that matches no browser
        // origin; downloads are navigations (attachment), not script reads.
        var cleanKey = ObjectKey.NewFor(Guid.NewGuid());
        var cleanBytes = Payloads.Clean("clean-download");
        var cleanVersion = (await admin.PutObjectAsync(new PutObjectRequest { BucketName = C, Key = cleanKey.Value, InputStream = new MemoryStream(cleanBytes) }, ct)).VersionId;
        var downloadUrl = new CleanStore(admin, downloadSigner, C, storage.ServiceUrl)
            .CreateDownloadGrant(new CleanObject(cleanKey, cleanVersion, cleanBytes.LongLength, Payloads.Sha256(cleanBytes)), TimeSpan.FromMinutes(2)).Value!;
        scenarios.Add(new BrowserScenario("clean-download-fetch", storage.AllowedOrigin, downloadUrl.ToString(), "GET", Cookies: Cookies));
        controls["clean-download"] = downloadUrl.ToString();
        controls["delete"] = deleteUrl;
        payloads["clean-download"] = cleanBytes;

        // Provider fallback: a bucket with NO CORS rule (the probe bucket), read from the disallowed origin.
        var probeKey = $"ws/{Guid.NewGuid():N}/{Guid.NewGuid():N}";
        var probeVersion = (await admin.PutObjectAsync(new PutObjectRequest { BucketName = SeaweedFsFixture.ProbeBucket, Key = probeKey, ContentBody = "synthetic" }, ct)).VersionId;
        var probeUrl = admin.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = SeaweedFsFixture.ProbeBucket, Key = probeKey, VersionId = probeVersion, Verb = HttpVerb.GET, Expires = DateTime.UtcNow.AddMinutes(2), Protocol = Protocol.HTTP });
        scenarios.Add(new BrowserScenario("no-rule-bucket-fetch", storage.DisallowedOrigin, probeUrl, "GET", Cookies: Cookies));

        var results = await BrowserRunner.RunAsync($"http://127.0.0.1:{new Uri(storage.ServiceUrl).Port}", scenarios, ct);
        foreach (var r in results.Values)
        {
            TestContext.Current.SendDiagnosticMessage($"browser {r.Id}: {r.Outcome} {r.Status} sent=[{string.Join(",", r.SentRequests.Select(q => q.Method))}] network=[{string.Join("; ", r.Network.Select(n => $"{n.Method}{(n.Preflight ? "(preflight)" : "")} status={n.Status} cors={n.CorsError}"))}]");
        }
        return new CorsRun(results, keys, payloads, controls);
    }

    private async Task<int> StoredVersions(ObjectKey key)
    {
        using var admin = storage.Client(storage.Admin);
        var listed = await admin.ListVersionsAsync(new ListVersionsRequest { BucketName = S, Prefix = key.Value }, TestContext.Current.CancellationToken);
        return listed.Versions?.Count(v => v.Key == key.Value && !v.IsDeleteMarker.GetValueOrDefault()) ?? 0;
    }

    private static void AssertNoApplicationCredentialsSent(BrowserResult result)
    {
        foreach (var request in result.SentRequests)
        {
            var headers = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value);
            Assert.False(headers.ContainsKey("authorization"), $"{result.Id}: Authorization sent");
            Assert.False(headers.ContainsKey("x-csrf-token") || headers.ContainsKey("x-xsrf-token"), $"{result.Id}: CSRF header sent");
            if (headers.TryGetValue("cookie", out var cookie))
            {
                Assert.DoesNotContain("dr_session", cookie, StringComparison.Ordinal);
                Assert.DoesNotContain("XSRF-TOKEN", cookie, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task Allowed_origin_bound_put_succeeds_exposes_only_the_version_id_and_sends_no_credentials()
    {
        var run = await RunAsync();
        var result = run.Results["allowed-put"];

        Assert.Equal("response", result.Outcome);
        Assert.Equal(200, result.Status);
        Assert.Contains("x-amz-version-id", result.ReadableHeaders!.Keys);
        Assert.All(result.ReadableHeaders.Keys, h => Assert.Contains(h, ExposableHeaders));
        Assert.Equal(1, await StoredVersions(run.Keys["allowed-put"]));
        var put = Assert.Single(result.SentRequests, r => r.Method == "PUT");
        Assert.False(put.Headers.ContainsKey("cookie"), "credentials: 'omit' sends no cookie at all");
        AssertNoApplicationCredentialsSent(result);
    }

    [Fact]
    public async Task Disallowed_origin_put_is_blocked_before_reaching_storage()
    {
        var run = await RunAsync();
        var result = run.Results["disallowed-put"];

        Assert.True(result.Blocked, result.Outcome);
        Assert.True(result.NeverSentAfterPreflight, "engine: the preflight failed and the PUT was never sent");
        Assert.Equal(0, await StoredVersions(run.Keys["disallowed-put"]));
    }

    [Theory]
    [InlineData("unlisted-header")]
    [InlineData("authorization-header")]
    [InlineData("csrf-header")]
    public async Task Headers_outside_the_rule_are_blocked_before_reaching_storage(string id)
    {
        var run = await RunAsync();
        var result = run.Results[id];

        Assert.True(result.Blocked, $"{id}: {result.Outcome}");
        Assert.True(result.NeverSentAfterPreflight, $"{id}: engine shows the actual request was never sent");
        Assert.Equal(0, await StoredVersions(run.Keys[id]));
    }

    [Fact]
    public async Task A_disallowed_method_is_blocked_and_the_existing_object_is_untouched()
    {
        var run = await RunAsync();
        var result = run.Results["delete-method"];

        Assert.True(result.Blocked, result.Outcome);
        Assert.True(result.NeverSentAfterPreflight, "engine: DELETE never sent");
        Assert.Equal(1, await StoredVersions(run.Keys["delete-method"]));

        // Positive control: the SAME URL deletes when sent outside a browser, so only CORS stopped it above.
        using var http = new HttpClient();
        using var response = await http.DeleteAsync(run.Controls["delete"], TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(0, await StoredVersions(run.Keys["delete-method"]));
    }

    [Fact]
    public async Task Allowed_origin_post_policy_upload_succeeds()
    {
        var run = await RunAsync();
        var result = run.Results["allowed-post"];

        Assert.Contains(result.SentRequests, r => r.Method == "POST"); // the header checks below are not vacuous
        Assert.Equal("response", result.Outcome);
        Assert.Equal(204, result.Status);
        Assert.Equal(1, await StoredVersions(run.Keys["allowed-post"]));
        AssertNoApplicationCredentialsSent(result);
    }

    /// <summary>
    /// CORS is not authorization. A multipart POST is a CORS "simple request": the browser sends it without a
    /// preflight and only hides the response. From a disallowed origin the signed policy is still honoured and the
    /// object IS stored. Only the signature (and its short lifetime) protects the upload, never CORS.
    /// </summary>
    [Fact]
    public async Task Disallowed_origin_post_is_unreadable_to_the_page_but_still_reaches_storage()
    {
        var run = await RunAsync();
        var result = run.Results["disallowed-post"];

        Assert.True(result.SentButUnreadable, "engine: no preflight, request sent, response hidden");
        Assert.Equal(1, await StoredVersions(run.Keys["disallowed-post"]));
    }

    /// <summary>
    /// Provider behaviour (risk R16, observed): SeaweedFS always answers Access-Control-Allow-Credentials: true. A
    /// page that opts into credentials: 'include' therefore gets a readable response AND the browser sends every
    /// cookie of the storage host. Here the application's session and CSRF cookies live on the same host, and
    /// they WERE sent to storage. The default client (credentials: 'omit') sends none (first test). Production
    /// needs a storage origin on a separate site with no application cookies, and a client that never uses
    /// 'include' (D02); a provider that cannot omit the header must be assessed in D01-T03.
    /// </summary>
    [Fact]
    public async Task Credentials_include_sends_same_host_application_cookies_to_storage()
    {
        var run = await RunAsync();
        var result = run.Results["credentials-include"];

        Assert.Equal("response", result.Outcome);
        var put = Assert.Single(result.SentRequests, r => r.Method == "PUT");
        Assert.True(put.Headers.TryGetValue("cookie", out var cookie), "GAP R16: credentials were expected to be sent (observed)");
        Assert.Contains("dr_session", cookie, StringComparison.Ordinal);
        Assert.Contains("XSRF-TOKEN", cookie, StringComparison.Ordinal);
        Assert.False(put.Headers.ContainsKey("authorization"));
        Assert.Equal(1, await StoredVersions(run.Keys["credentials-include"]));
    }

    /// <summary>Downloads are navigations (attachment); scripts on any origin must not read clean bytes.</summary>
    [Fact]
    public async Task A_clean_download_cannot_be_read_cross_origin()
    {
        var run = await RunAsync();
        Assert.True(run.Results["clean-download-fetch"].SentButUnreadable, "engine: the GET was answered but hidden from the page");

        // Positive control: the same grant works as a navigation-style download (attachment, exact bytes).
        using var http = new HttpClient();
        using var response = await http.GetAsync(run.Controls["clean-download"], TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(run.Payloads["clean-download"], await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Provider behaviour (risk R17): a bucket with NO CORS configuration is readable cross-origin from ANY origin,
    /// because SeaweedFS falls back to a permissive global default. "No rule" therefore does not mean "no browser
    /// access"; every bucket needs an explicit rule (the fixture gives clean one), and the production provider's
    /// default must be checked (D01-T03).
    /// </summary>
    [Fact]
    public async Task A_bucket_without_a_cors_rule_is_readable_from_any_origin()
    {
        var run = await RunAsync();
        var result = run.Results["no-rule-bucket-fetch"];
        Assert.Equal("response", result.Outcome);
        Assert.Equal(200, result.Status);
    }
}
