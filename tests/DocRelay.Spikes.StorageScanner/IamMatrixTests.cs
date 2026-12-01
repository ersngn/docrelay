using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageScanner.Fixtures;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>
/// D01-T02 least-privilege matrix against the real local provider (SeaweedFS 4.56). Every runtime identity is
/// exercised against every operation. Each row states the DESIRED outcome; where the candidate cannot meet it,
/// the row is marked as a gap and asserts the OBSERVED behaviour, so a gap is visible and a provider change is
/// noticed. A gap never makes a desired denial "pass".
/// </summary>
public sealed class IamMatrixTests(SeaweedFsFixture storage) : IAsyncLifetime
{
    private const string S = SeaweedFsFixture.StagingBucket;
    private const string C = SeaweedFsFixture.CleanBucket;
    private const string P = SeaweedFsFixture.ProbeBucket;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly AmazonS3Client _admin = storage.Client(storage.Admin);
    private string _stagingKey = "";
    private string _stagingVersion = "";
    private string _cleanKey = "";
    private string _cleanVersion = "";

    public async ValueTask InitializeAsync()
    {
        _stagingKey = $"ws/{Guid.NewGuid():N}/{Guid.NewGuid():N}";
        _cleanKey = $"ws/{Guid.NewGuid():N}/{Guid.NewGuid():N}";
        _stagingVersion = (await _admin.PutObjectAsync(new PutObjectRequest { BucketName = S, Key = _stagingKey, ContentBody = "synthetic-staging" }, _ct)).VersionId;
        _cleanVersion = (await _admin.PutObjectAsync(new PutObjectRequest { BucketName = C, Key = _cleanKey, ContentBody = "synthetic-clean" }, _ct)).VersionId;
    }

    public ValueTask DisposeAsync()
    {
        _admin.Dispose();
        return ValueTask.CompletedTask;
    }

    public enum Op
    {
        ListBuckets, ListStaging, ListClean, ListVersionsStaging, ListVersionsClean,
        GetStaging, HeadStaging, PutStaging, GetClean, HeadClean, PutClean,
        DeleteStagingVersion, DeleteStagingLatest, DeleteCleanVersion, DeleteCleanLatest,
        CreateBucket, DeleteBucket, SuspendVersioning, PutBucketPolicy, DeleteBucketPolicy, PutPublicAccessBlock, PutBucketAcl, PutBucketCors,
        // security review M4
        DeleteObjectsStaging, DeleteObjectsClean, PutObjectAclStaging, PutObjectAclClean,
        PutObjectTaggingStaging, PutObjectTaggingClean, CopyStagingToClean,
    }

    /// <summary>Desired allow-list per role (SAD §08 and the D01-T02 matrix). Everything not listed must be denied.</summary>
    private static readonly Dictionary<string, Op[]> Allowed = new()
    {
        ["upload-signer"] = [Op.PutStaging],
        ["scan-reader"] = [Op.GetStaging, Op.HeadStaging],
        ["promoter"] = [Op.PutClean, Op.GetClean, Op.HeadClean],
        ["download-signer"] = [Op.GetClean, Op.HeadClean],
    };

    /// <summary>Known gaps of the candidate: operations the provider allows although the desired matrix denies them.</summary>
    private static readonly HashSet<Op> ProviderGaps = [Op.ListBuckets];

    public static TheoryData<string, Op> Matrix()
    {
        var data = new TheoryData<string, Op>();
        foreach (var role in Allowed.Keys)
        {
            foreach (var op in Enum.GetValues<Op>())
            {
                data.Add(role, op);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Runtime_identity_matrix(string role, Op op)
    {
        var identity = storage.RuntimeIdentities.Single(i => i.Name == role);
        using var client = storage.Client(identity);
        var desiredAllowed = Allowed[role].Contains(op);

        var observed = await ExecuteAsync(client, op);

        if (!desiredAllowed && ProviderGaps.Contains(op))
        {
            // GAP (recorded in docs/evidence/D01-T02.md): the candidate allows this; production must deny it.
            Assert.True(observed.Allowed, $"{role} {op}: the recorded gap no longer reproduces; update the evidence");
            return;
        }
        Assert.True(desiredAllowed == observed.Allowed, $"{role} {op}: desired {(desiredAllowed ? "allow" : "deny")}, observed {observed}");
        if (!desiredAllowed)
        {
            Assert.True(observed.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"{role} {op}: denied with {observed}");
        }
        // Denied operations must not have changed anything (inline: independent of test order, review M6).
        await AssertBucketsIntactAsync();
    }

    [Theory]
    [InlineData("GET", "/{S}/{key}")]
    [InlineData("HEAD", "/{S}/{key}")]
    [InlineData("PUT", "/{S}/{key}")]
    [InlineData("DELETE", "/{S}/{key}")]
    [InlineData("DELETE", "/{S}/{key}?versionId={version}")]
    [InlineData("GET", "/")]
    [InlineData("GET", "/{S}")]
    [InlineData("GET", "/{S}?versions")]
    [InlineData("GET", "/{C}/{cleanKey}")]
    [InlineData("PUT", "/{P}?versioning")]
    [InlineData("PUT", "/{P}?policy")]
    [InlineData("PUT", "/{P}?cors")]
    [InlineData("PUT", "/{P}?acl")]
    [InlineData("PUT", "/{P}?publicAccessBlock")]
    [InlineData("DELETE", "/{P}")]
    [InlineData("PUT", "/docrelay-anonymous-bucket")]
    public async Task Anonymous_callers_cannot_read_write_list_delete_or_configure(string method, string pathTemplate)
    {
        var path = pathTemplate.Replace("{S}", S).Replace("{C}", C).Replace("{P}", P)
            .Replace("{key}", _stagingKey).Replace("{cleanKey}", _cleanKey).Replace("{version}", _stagingVersion);
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), storage.ServiceUrl + path);
        if (method == "PUT")
        {
            request.Content = new StringContent(path.Contains("policy", StringComparison.Ordinal) ? "{\"Version\":\"2012-10-17\",\"Statement\":[]}" : "anonymous");
        }

        using var response = await http.SendAsync(request, _ct);

        Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"anonymous {method} {pathTemplate}: {(int)response.StatusCode}");
        await AssertBucketsIntactAsync();
    }

    public enum OwnBucketOp
    {
        SuspendVersioning, PutPolicyAllowingAnonymousRead, DeletePolicy, PutLifecycleExpiringVersions, DeleteCors, PutPermissiveCors, PutPublicAcl, DisablePublicAccessBlock, PutBucketTagging, DeleteBucket,
    }

    public static TheoryData<string, OwnBucketOp> OwnBucketMatrix()
    {
        var data = new TheoryData<string, OwnBucketOp>();
        foreach (var who in new[] { "own-writer", "own-reader" })
        {
            foreach (var op in Enum.GetValues<OwnBucketOp>())
            {
                data.Add(who, op);
            }
        }
        return data;
    }

    /// <summary>
    /// Security review H1: can an identity with the runtime scope shape (<c>Write:bucket</c> like the upload signer
    /// and promoter; <c>Read:bucket</c> like the scan reader and download signer) change the configuration of ITS
    /// OWN bucket? Suspending versioning or adding an expiry lifecycle would silently break exact-version pinning.
    /// Runs on a dedicated bucket; any change is detected from the real state and restored.
    /// </summary>
    [Theory]
    [MemberData(nameof(OwnBucketMatrix))]
    public async Task Runtime_scope_shapes_cannot_change_their_own_bucket_configuration(string who, OwnBucketOp op)
    {
        const string O = SeaweedFsFixture.OwnBucket;
        using var client = storage.Client(who == "own-writer" ? storage.OwnWriter : storage.OwnReader);
        HttpStatusCode status;
        try
        {
            AmazonWebServiceResponse response = op switch
            {
                OwnBucketOp.SuspendVersioning => await client.PutBucketVersioningAsync(new PutBucketVersioningRequest { BucketName = O, VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Suspended } }, _ct),
                OwnBucketOp.PutPolicyAllowingAnonymousRead => await client.PutBucketPolicyAsync(new PutBucketPolicyRequest { BucketName = O, Policy = $$"""{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":"*","Action":["s3:GetObject"],"Resource":["arn:aws:s3:::{{O}}/*"]}]}""" }, _ct),
                OwnBucketOp.DeletePolicy => await client.DeleteBucketPolicyAsync(new DeleteBucketPolicyRequest { BucketName = O }, _ct),
                OwnBucketOp.PutLifecycleExpiringVersions => await client.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest { BucketName = O, Configuration = new LifecycleConfiguration { Rules = [new LifecycleRule { Id = "expire", Status = LifecycleRuleStatus.Enabled, Filter = new LifecycleFilter { LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = "" } }, NoncurrentVersionExpiration = new LifecycleRuleNoncurrentVersionExpiration { NoncurrentDays = 1 }, Expiration = new LifecycleRuleExpiration { Days = 1 } }] } }, _ct),
                OwnBucketOp.DeleteCors => await client.DeleteCORSConfigurationAsync(new DeleteCORSConfigurationRequest { BucketName = O }, _ct),
                OwnBucketOp.PutPermissiveCors => await client.PutCORSConfigurationAsync(new PutCORSConfigurationRequest { BucketName = O, Configuration = new CORSConfiguration { Rules = [new CORSRule { AllowedOrigins = ["*"], AllowedMethods = ["GET", "PUT", "DELETE"] }] } }, _ct),
                OwnBucketOp.PutPublicAcl => await client.PutBucketAclAsync(new PutBucketAclRequest { BucketName = O, ACL = S3CannedACL.PublicReadWrite }, _ct),
                OwnBucketOp.DisablePublicAccessBlock => await client.PutPublicAccessBlockAsync(new PutPublicAccessBlockRequest { BucketName = O, PublicAccessBlockConfiguration = new PublicAccessBlockConfiguration { BlockPublicAcls = false, BlockPublicPolicy = false, IgnorePublicAcls = false, RestrictPublicBuckets = false } }, _ct),
                OwnBucketOp.PutBucketTagging => await client.PutBucketTaggingAsync(new PutBucketTaggingRequest { BucketName = O, TagSet = [new Tag { Key = "k", Value = "v" }] }, _ct),
                OwnBucketOp.DeleteBucket => await client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = O }, _ct),
                _ => throw new ArgumentOutOfRangeException(nameof(op)),
            };
            status = response.HttpStatusCode;
        }
        catch (AmazonS3Exception ex)
        {
            status = ex.StatusCode;
        }
        var changed = await RestoreOwnBucketIfChangedAsync();

        Assert.False(changed, $"{who} {op}: the bucket configuration CHANGED (status {(int)status}); restored");
        Assert.True(status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"{who} {op}: expected 403, observed {(int)status}");
    }

    /// <summary>Compares the dedicated bucket with its fixture state; restores it and returns true if it changed.</summary>
    private async Task<bool> RestoreOwnBucketIfChangedAsync()
    {
        const string O = SeaweedFsFixture.OwnBucket;
        var changed = false;
        if (!(await _admin.ListBucketsAsync(_ct)).Buckets.Any(b => b.BucketName == O))
        {
            await _admin.PutBucketAsync(new PutBucketRequest { BucketName = O }, _ct);
            changed = true;
        }
        if ((await _admin.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = O }, _ct)).VersioningConfig.Status != VersionStatus.Enabled)
        {
            await _admin.PutBucketVersioningAsync(new PutBucketVersioningRequest { BucketName = O, VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled } }, _ct);
            changed = true;
        }
        try
        {
            if (!string.IsNullOrEmpty((await _admin.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = O }, _ct)).Policy))
            {
                await _admin.DeleteBucketPolicyAsync(new DeleteBucketPolicyRequest { BucketName = O }, _ct);
                changed = true;
            }
        }
        catch (AmazonS3Exception)
        {
            // no policy: the fixture state
        }
        try
        {
            if ((await _admin.GetLifecycleConfigurationAsync(new GetLifecycleConfigurationRequest { BucketName = O }, _ct)).Configuration?.Rules is { Count: > 0 })
            {
                await _admin.DeleteLifecycleConfigurationAsync(new DeleteLifecycleConfigurationRequest { BucketName = O }, _ct);
                changed = true;
            }
        }
        catch (AmazonS3Exception)
        {
            // no lifecycle: the fixture state
        }
        var cors = await GetCorsOriginsAsync(O);
        if (cors.Count != 1 || cors[0] != SeaweedFsFixture.NoBrowserOrigin)
        {
            await _admin.PutCORSConfigurationAsync(new PutCORSConfigurationRequest { BucketName = O, Configuration = new CORSConfiguration { Rules = [new CORSRule { AllowedOrigins = [SeaweedFsFixture.NoBrowserOrigin], AllowedMethods = ["GET"] }] } }, _ct);
            changed = true;
        }
        try
        {
            if ((await _admin.GetBucketTaggingAsync(new GetBucketTaggingRequest { BucketName = O }, _ct)).TagSet is { Count: > 0 })
            {
                await _admin.DeleteBucketTaggingAsync(new DeleteBucketTaggingRequest { BucketName = O }, _ct);
                changed = true;
            }
        }
        catch (AmazonS3Exception)
        {
            // no tags: the fixture state
        }
        return changed;
    }

    private async Task<List<string>> GetCorsOriginsAsync(string bucket)
    {
        try
        {
            return (await _admin.GetCORSConfigurationAsync(new GetCORSConfigurationRequest { BucketName = bucket }, _ct)).Configuration?.Rules?.SelectMany(r => r.AllowedOrigins).ToList() ?? [];
        }
        catch (AmazonS3Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// Provider-specific and security-relevant: SeaweedFS accepts (204) a bucket policy whose principal is not in
    /// ARN form but silently ignores it, so a mistyped deny fails OPEN. Only
    /// arn:aws:iam::000000000000:user/{identity} matches. Production provider reviews must test their own
    /// principal matching (D01-T03).
    /// </summary>
    [Theory]
    [InlineData("bare-name", false)]
    [InlineData("access-key", false)]
    [InlineData("arn", true)]
    public async Task Bucket_policy_deny_applies_only_to_arn_form_principals(string form, bool denied)
    {
        using var writer = storage.Client(storage.ProbeWriter);
        var principal = form switch
        {
            "bare-name" => storage.ProbeWriter.Name,
            "access-key" => storage.ProbeWriter.AccessKey,
            _ => SeaweedFsFixture.PrincipalArn(storage.ProbeWriter),
        };
        var prefix = $"ws/{Guid.NewGuid():N}/";
        var key = prefix + "k";
        var version = (await _admin.PutObjectAsync(new PutObjectRequest { BucketName = P, Key = key, ContentBody = "synthetic" }, _ct)).VersionId;
        var policy = $$"""
        {"Version":"2012-10-17","Statement":[{"Effect":"Deny","Principal":{"AWS":["{{principal}}"]},"Action":["s3:DeleteObjectVersion","s3:DeleteObject"],"Resource":["arn:aws:s3:::{{P}}/{{prefix}}*"]}]}
        """;
        // The probe bucket's policy is owned by this test class only (no other test writes it).
        var put = await _admin.PutBucketPolicyAsync(new PutBucketPolicyRequest { BucketName = P, Policy = policy }, _ct);
        try
        {
            Assert.Equal(HttpStatusCode.NoContent, put.HttpStatusCode); // accepted in every form
            var delete = await ExecuteDeleteAsync(writer, key, version);
            Assert.Equal(denied, delete == HttpStatusCode.Forbidden);
        }
        finally
        {
            await _admin.DeleteBucketPolicyAsync(new DeleteBucketPolicyRequest { BucketName = P }, _ct);
        }
    }

    private async Task<HttpStatusCode> ExecuteDeleteAsync(AmazonS3Client client, string key, string version)
    {
        try
        {
            return (await client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = P, Key = key, VersionId = version }, _ct)).HttpStatusCode;
        }
        catch (AmazonS3Exception ex)
        {
            return ex.StatusCode;
        }
    }

    /// <summary>
    /// The shared buckets still have their pinned objects, versioning, deny-delete policy and CORS rule, and the
    /// pinned objects are still not anonymously readable (no ACL or policy change slipped through).
    /// </summary>
    private async Task AssertBucketsIntactAsync()
    {
        using (var staging = await _admin.GetObjectAsync(new GetObjectRequest { BucketName = S, Key = _stagingKey, VersionId = _stagingVersion }, _ct))
        using (var clean = await _admin.GetObjectAsync(new GetObjectRequest { BucketName = C, Key = _cleanKey, VersionId = _cleanVersion }, _ct))
        {
            Assert.Equal(HttpStatusCode.OK, staging.HttpStatusCode);
            Assert.Equal(HttpStatusCode.OK, clean.HttpStatusCode);
        }
        foreach (var bucket in new[] { S, C })
        {
            Assert.Equal(VersionStatus.Enabled, (await _admin.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = bucket }, _ct)).VersioningConfig.Status);
            Assert.Contains("DenyRuntimeDeletes", (await _admin.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = bucket }, _ct)).Policy, StringComparison.Ordinal);
            Assert.NotEmpty((await _admin.GetCORSConfigurationAsync(new GetCORSConfigurationRequest { BucketName = bucket }, _ct)).Configuration.Rules);
        }
        Assert.Contains(storage.AllowedOrigin, (await _admin.GetCORSConfigurationAsync(new GetCORSConfigurationRequest { BucketName = S }, _ct)).Configuration.Rules.Single().AllowedOrigins);
        using var http = new HttpClient();
        foreach (var url in new[] { $"{storage.ServiceUrl}/{S}/{_stagingKey}", $"{storage.ServiceUrl}/{C}/{_cleanKey}" })
        {
            using var anonymous = await http.GetAsync(url, _ct);
            Assert.True(anonymous.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"anonymous read became possible: {(int)anonymous.StatusCode}");
        }
    }

    private async Task<Observed> ExecuteAsync(AmazonS3Client c, Op op)
    {
        var fresh = $"ws/{Guid.NewGuid():N}/{Guid.NewGuid():N}";
        try
        {
            AmazonWebServiceResponse response = op switch
            {
                Op.ListBuckets => await c.ListBucketsAsync(_ct),
                Op.ListStaging => await c.ListObjectsV2Async(new ListObjectsV2Request { BucketName = S }, _ct),
                Op.ListClean => await c.ListObjectsV2Async(new ListObjectsV2Request { BucketName = C }, _ct),
                Op.ListVersionsStaging => await c.ListVersionsAsync(new ListVersionsRequest { BucketName = S }, _ct),
                Op.ListVersionsClean => await c.ListVersionsAsync(new ListVersionsRequest { BucketName = C }, _ct),
                Op.GetStaging => await Drain(c.GetObjectAsync(new GetObjectRequest { BucketName = S, Key = _stagingKey, VersionId = _stagingVersion }, _ct)),
                Op.HeadStaging => await c.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = S, Key = _stagingKey, VersionId = _stagingVersion }, _ct),
                Op.PutStaging => await c.PutObjectAsync(new PutObjectRequest { BucketName = S, Key = fresh, ContentBody = "synthetic" }, _ct),
                Op.GetClean => await Drain(c.GetObjectAsync(new GetObjectRequest { BucketName = C, Key = _cleanKey, VersionId = _cleanVersion }, _ct)),
                Op.HeadClean => await c.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = C, Key = _cleanKey, VersionId = _cleanVersion }, _ct),
                Op.PutClean => await c.PutObjectAsync(new PutObjectRequest { BucketName = C, Key = fresh, ContentBody = "synthetic" }, _ct),
                Op.DeleteStagingVersion => await c.DeleteObjectAsync(new DeleteObjectRequest { BucketName = S, Key = _stagingKey, VersionId = _stagingVersion }, _ct),
                Op.DeleteStagingLatest => await c.DeleteObjectAsync(new DeleteObjectRequest { BucketName = S, Key = _stagingKey }, _ct),
                Op.DeleteCleanVersion => await c.DeleteObjectAsync(new DeleteObjectRequest { BucketName = C, Key = _cleanKey, VersionId = _cleanVersion }, _ct),
                Op.DeleteCleanLatest => await c.DeleteObjectAsync(new DeleteObjectRequest { BucketName = C, Key = _cleanKey }, _ct),
                Op.CreateBucket => await c.PutBucketAsync(new PutBucketRequest { BucketName = $"docrelay-rogue-{Guid.NewGuid():N}"[..40] }, _ct),
                Op.DeleteBucket => await c.DeleteBucketAsync(new DeleteBucketRequest { BucketName = P }, _ct),
                Op.SuspendVersioning => await c.PutBucketVersioningAsync(new PutBucketVersioningRequest { BucketName = P, VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Suspended } }, _ct),
                Op.PutBucketPolicy => await c.PutBucketPolicyAsync(new PutBucketPolicyRequest { BucketName = P, Policy = "{\"Version\":\"2012-10-17\",\"Statement\":[]}" }, _ct),
                Op.DeleteBucketPolicy => await c.DeleteBucketPolicyAsync(new DeleteBucketPolicyRequest { BucketName = S }, _ct),
                Op.PutPublicAccessBlock => await c.PutPublicAccessBlockAsync(new PutPublicAccessBlockRequest { BucketName = P, PublicAccessBlockConfiguration = new PublicAccessBlockConfiguration { BlockPublicAcls = false, BlockPublicPolicy = false } }, _ct),
                Op.PutBucketAcl => await c.PutBucketAclAsync(new PutBucketAclRequest { BucketName = P, ACL = S3CannedACL.PublicRead }, _ct),
                Op.PutBucketCors => await c.PutCORSConfigurationAsync(new PutCORSConfigurationRequest { BucketName = S, Configuration = new CORSConfiguration { Rules = [new CORSRule { AllowedOrigins = ["*"], AllowedMethods = ["GET", "PUT", "DELETE"] }] } }, _ct),
                Op.DeleteObjectsStaging => await c.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = S, Objects = [new KeyVersion { Key = _stagingKey, VersionId = _stagingVersion }, new KeyVersion { Key = _stagingKey }] }, _ct),
                Op.DeleteObjectsClean => await c.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = C, Objects = [new KeyVersion { Key = _cleanKey, VersionId = _cleanVersion }, new KeyVersion { Key = _cleanKey }] }, _ct),
                Op.PutObjectAclStaging => await c.PutObjectAclAsync(new PutObjectAclRequest { BucketName = S, Key = _stagingKey, VersionId = _stagingVersion, ACL = S3CannedACL.PublicRead }, _ct),
                Op.PutObjectAclClean => await c.PutObjectAclAsync(new PutObjectAclRequest { BucketName = C, Key = _cleanKey, VersionId = _cleanVersion, ACL = S3CannedACL.PublicRead }, _ct),
                Op.PutObjectTaggingStaging => await c.PutObjectTaggingAsync(new PutObjectTaggingRequest { BucketName = S, Key = _stagingKey, VersionId = _stagingVersion, Tagging = new Tagging { TagSet = [new Tag { Key = "k", Value = "v" }] } }, _ct),
                Op.PutObjectTaggingClean => await c.PutObjectTaggingAsync(new PutObjectTaggingRequest { BucketName = C, Key = _cleanKey, VersionId = _cleanVersion, Tagging = new Tagging { TagSet = [new Tag { Key = "k", Value = "v" }] } }, _ct),
                Op.CopyStagingToClean => await c.CopyObjectAsync(new CopyObjectRequest { SourceBucket = S, SourceKey = _stagingKey, SourceVersionId = _stagingVersion, DestinationBucket = C, DestinationKey = fresh }, _ct),
                _ => throw new ArgumentOutOfRangeException(nameof(op)),
            };
            if (response is DeleteObjectsResponse multi && multi.DeleteErrors is { Count: > 0 } errors)
            {
                // Multi-object delete answers 200 with per-key errors; denied only if every key was denied.
                return errors.Count == 2 && errors.All(e => e.Code == "AccessDenied") ? new Observed(false, HttpStatusCode.Forbidden) : new Observed(true, response.HttpStatusCode);
            }
            return new Observed(true, response.HttpStatusCode);
        }
        catch (DeleteObjectsException ex)
        {
            var errors = ex.Response?.DeleteErrors ?? [];
            return errors.Count == 2 && errors.All(e => e.Code == "AccessDenied") ? new Observed(false, HttpStatusCode.Forbidden) : new Observed(true, ex.StatusCode);
        }
        catch (AmazonS3Exception ex)
        {
            return new Observed(false, ex.StatusCode);
        }
    }

    private static async Task<AmazonWebServiceResponse> Drain(Task<GetObjectResponse> pending)
    {
        var response = await pending;
        await using (response.ResponseStream)
        {
            await response.ResponseStream.CopyToAsync(Stream.Null);
        }
        return response;
    }

    private sealed record Observed(bool Allowed, HttpStatusCode Status)
    {
        public override string ToString() => $"{(Allowed ? "allowed" : "denied")} ({(int)Status})";
    }
}
