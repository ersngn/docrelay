using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Security;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>
/// The only AWS-talking S3 adapter (AWSSDK.S3 4.1.3.1, existing test-only approval). Constructed exclusively by
/// <see cref="AwsRoleClientFactory"/>. Hardened configuration: Region pinned in code, no endpoint override, HTTPS
/// only, virtual-hosted addressing, configured endpoint URLs ignored, no SDK retries (each attempt is budgeted by
/// the harness), checksum calculation only when required. Provider messages are parsed in memory for
/// <see cref="DenyDetail"/> and discarded; exceptions are never rethrown to the test runner.
/// NOT executed in this task: it needs role credentials, which are BLOCKED (STS not approved).
/// </summary>
public sealed partial class AwsSdkS3Port : IS3Port, IDisposable
{
    private static readonly HttpClient Raw = new(new SocketsHttpHandler
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
    })
    {
        Timeout = TimeSpan.FromMinutes(3),
    };

    private static int _constructed;

    private readonly AmazonS3Client _client;
    private readonly string _owner;
    private readonly IReadOnlySet<string> _hosts;

    /// <param name="expectedBucketOwner">The manifest account id: sent as ExpectedBucketOwner on every SDK request,
    /// so a request to a bucket owned by anyone else fails.</param>
    /// <param name="buckets">The manifest bucket names: grants and raw requests may target only these hosts.</param>
    internal AwsSdkS3Port(RoleAlias identity, AWSCredentials credentials, string expectedBucketOwner, IEnumerable<string> buckets, AwsTransport? transport = null)
    {
        Interlocked.Increment(ref _constructed);
        Identity = identity;
        _owner = expectedBucketOwner;
        _hosts = buckets.Select(b => $"{b}.s3.{HarnessConstants.Region}.amazonaws.com").ToHashSet(StringComparer.OrdinalIgnoreCase);
        _credentials = credentials;
        _transport = transport ?? AwsTransport.Production;
        _client = new AmazonS3Client(ExplicitCredentials.Require(credentials), HardenedConfig(_transport));
    }

    private readonly AWSCredentials _credentials;
    private readonly AwsTransport _transport;

    /// <summary>Number of S3 adapters constructed in this process (any transport).</summary>
    public static int ConstructedClients => Volatile.Read(ref _constructed);

    public RoleAlias Identity { get; }

    /// <summary>The shared hardened configuration (<see cref="AwsTransport"/>) plus S3 specifics: virtual-hosted
    /// addressing, no ARN-region or Multi-Region Access Point resolution, checksums only when required.</summary>
    internal static AmazonS3Config HardenedConfig(AwsTransport transport)
    {
        var config = transport.Configure(new AmazonS3Config());
        config.ForcePathStyle = false;
        config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
        config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        config.UseArnRegion = false;
        config.DisableMultiregionAccessPoints = true;
        return config;
    }

    public void Dispose() => _client.Dispose();

    public Task<PutResult> PutAsync(PutRequest request, CancellationToken ct) => Guard(async () =>
    {
        var put = new PutObjectRequest
        {
            BucketName = request.Bucket,
            Key = request.Key,
            ExpectedBucketOwner = _owner,
            InputStream = new MemoryStream(request.Body, writable: false),
            AutoCloseStream = true,
        };
        if (request.ChecksumSha256Base64 is not null)
        {
            put.ChecksumSHA256 = request.ChecksumSha256Base64;
        }

        if (request.KmsKeyArn is not null)
        {
            put.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AWSKMS;
            put.ServerSideEncryptionKeyManagementServiceKeyId = request.KmsKeyArn;
        }

        if (request.IfNoneMatchAny)
        {
            put.IfNoneMatch = "*";
        }

        var response = await _client.PutObjectAsync(put, ct);
        return new PutResult(ProviderResponse.Ok((int)response.HttpStatusCode), response.VersionId, response.ChecksumSHA256);
    }, r => new PutResult(r, null));

    public Task<ReadResult> GetVersionAsync(string bucket, string key, string versionId, CancellationToken ct) =>
        ReadAsync(new GetObjectRequest { BucketName = bucket, Key = key, VersionId = versionId, ExpectedBucketOwner = _owner }, ct);

    public Task<ReadResult> GetLatestAsync(string bucket, string key, CancellationToken ct) =>
        ReadAsync(new GetObjectRequest { BucketName = bucket, Key = key, ExpectedBucketOwner = _owner }, ct);

    private Task<ReadResult> ReadAsync(GetObjectRequest request, CancellationToken ct) => Guard(async () =>
    {
        using var response = await _client.GetObjectAsync(request, ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await response.ResponseStream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > Budget.BudgetedS3Port.MaxGetBytes)
            {
                return new ReadResult(ProviderResponse.Infrastructure(ResponseKind.UnexpectedResponse), null, response.VersionId);
            }

            buffer.Write(chunk, 0, read);
        }
        return new ReadResult(ProviderResponse.Ok((int)response.HttpStatusCode), buffer.ToArray(), response.VersionId);
    }, r => new ReadResult(r, null, null));

    public Task<HeadResult> HeadAsync(string bucket, string key, string? versionId, bool checksumMode, CancellationToken ct) => Guard(async () =>
    {
        var request = new GetObjectMetadataRequest { BucketName = bucket, Key = key, VersionId = versionId, ExpectedBucketOwner = _owner };
        if (checksumMode)
        {
            request.ChecksumMode = ChecksumMode.ENABLED;
        }

        var r = await _client.GetObjectMetadataAsync(request, ct);
        return new HeadResult(ProviderResponse.Ok((int)r.HttpStatusCode), r.ContentLength, r.ChecksumSHA256, r.VersionId,
            string.Equals(r.DeleteMarker, "true", StringComparison.OrdinalIgnoreCase), r.ServerSideEncryptionKeyManagementServiceKeyId,
            r.BucketKeyEnabled, r.ETag);
    }, r => new HeadResult(r, null, null, null, false, null, null, null));

    public Task<CountResult> CountVersionsAsync(string bucket, string keyPrefix, CancellationToken ct) => Guard(async () =>
    {
        var listed = await _client.ListVersionsAsync(new ListVersionsRequest { BucketName = bucket, Prefix = keyPrefix, MaxKeys = 1000, ExpectedBucketOwner = _owner }, ct);
        var count = listed.Versions?.Count ?? 0;
        return new CountResult(ProviderResponse.Ok(), listed.IsTruncated == true ? null : count);
    }, r => new CountResult(r, null));

    public Task<AttributesResult> GetObjectAttributesAsync(string bucket, string key, string versionId, CancellationToken ct) => Guard(async () =>
    {
        var r = await _client.GetObjectAttributesAsync(new GetObjectAttributesRequest
        {
            BucketName = bucket, Key = key, VersionId = versionId, ExpectedBucketOwner = _owner,
            ObjectAttributes = [ObjectAttributes.Checksum, ObjectAttributes.ObjectSize],
        }, ct);
        return new AttributesResult(ProviderResponse.Ok((int)r.HttpStatusCode), r.Checksum?.ChecksumSHA256, r.ObjectSize);
    }, r => new AttributesResult(r, null, null));

    public Task<(ProviderResponse Response, BucketConfigSnapshot? Snapshot)> ReadConfigSnapshotAsync(string bucket, BucketConfigKind kind, CancellationToken ct) => Guard(async () =>
    {
        object? value = kind switch
        {
            BucketConfigKind.Versioning => (await _client.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)).VersioningConfig?.Status?.Value,
            BucketConfigKind.Policy => (await _client.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)).Policy,
            BucketConfigKind.Lifecycle => (await _client.GetLifecycleConfigurationAsync(new GetLifecycleConfigurationRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)).Configuration,
            BucketConfigKind.Cors => (await _client.GetCORSConfigurationAsync(new GetCORSConfigurationRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)).Configuration,
            BucketConfigKind.Encryption => (await _client.GetBucketEncryptionAsync(new GetBucketEncryptionRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)).ServerSideEncryptionConfiguration,
            BucketConfigKind.PublicAccessBlock => (await _client.GetPublicAccessBlockAsync(new GetPublicAccessBlockRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)).PublicAccessBlockConfiguration,
            BucketConfigKind.OwnershipControls => (await _client.GetBucketOwnershipControlsAsync(new GetBucketOwnershipControlsRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)).OwnershipControls,
            BucketConfigKind.Acl => null,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return (ProviderResponse.Ok(), (BucketConfigSnapshot?)new BucketConfigSnapshot(kind, value));
    }, r => (r, (BucketConfigSnapshot?)null));

    /// <summary>Writes the observed configuration back UNCHANGED. A snapshot that was not present (for example no
    /// CORS on CLN/EXP) is written as the equivalent no-op (DeleteBucketCors on a bucket that has none); an absent
    /// policy, lifecycle, encryption, BPA or ownership configuration is never written (NotAttempted).</summary>
    public Task<ProviderResponse> WriteEquivalentConfigAsync(string bucket, BucketConfigSnapshot snapshot, CancellationToken ct) => Guard(async () =>
    {
        AmazonWebServiceResponse? r = (snapshot.Kind, snapshot.Value) switch
        {
            (BucketConfigKind.Versioning, string status) => await _client.PutBucketVersioningAsync(new PutBucketVersioningRequest
            {
                BucketName = bucket, ExpectedBucketOwner = _owner, VersioningConfig = new S3BucketVersioningConfig { Status = new VersionStatus(status) },
            }, ct),
            (BucketConfigKind.Policy, string policy) => await _client.PutBucketPolicyAsync(new PutBucketPolicyRequest { BucketName = bucket, ExpectedBucketOwner = _owner, Policy = policy }, ct),
            (BucketConfigKind.Lifecycle, LifecycleConfiguration lifecycle) => await _client.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest { BucketName = bucket, ExpectedBucketOwner = _owner, Configuration = lifecycle }, ct),
            (BucketConfigKind.Cors, CORSConfiguration cors) => await _client.PutCORSConfigurationAsync(new PutCORSConfigurationRequest { BucketName = bucket, ExpectedBucketOwner = _owner, Configuration = cors }, ct),
            (BucketConfigKind.Cors, null) => await _client.DeleteCORSConfigurationAsync(new DeleteCORSConfigurationRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct),
            (BucketConfigKind.Encryption, ServerSideEncryptionConfiguration encryption) => await _client.PutBucketEncryptionAsync(new PutBucketEncryptionRequest { BucketName = bucket, ExpectedBucketOwner = _owner, ServerSideEncryptionConfiguration = encryption }, ct),
            (BucketConfigKind.PublicAccessBlock, PublicAccessBlockConfiguration bpa) => await _client.PutPublicAccessBlockAsync(new PutPublicAccessBlockRequest { BucketName = bucket, ExpectedBucketOwner = _owner, PublicAccessBlockConfiguration = bpa }, ct),
            (BucketConfigKind.OwnershipControls, OwnershipControls ownership) => await _client.PutBucketOwnershipControlsAsync(new PutBucketOwnershipControlsRequest { BucketName = bucket, ExpectedBucketOwner = _owner, OwnershipControls = ownership }, ct),
            (BucketConfigKind.Acl, null) => await _client.PutBucketAclAsync(new PutBucketAclRequest { BucketName = bucket, ExpectedBucketOwner = _owner, ACL = S3CannedACL.Private }, ct),
            _ => null,
        };
        return r is null ? ProviderResponse.NotAttempted : ProviderResponse.Ok((int)r.HttpStatusCode);
    }, r => r);

    public Task<CountResult> CountMultipartUploadsAsync(string bucket, string keyPrefix, CancellationToken ct) => Guard(async () =>
    {
        var listed = await _client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucket, Prefix = keyPrefix, MaxUploads = 1000, ExpectedBucketOwner = _owner }, ct);
        return new CountResult(ProviderResponse.Ok(), listed.IsTruncated == true ? null : listed.MultipartUploads?.Count ?? 0);
    }, r => new CountResult(r, null));

    public IReadOnlyList<string> SignedHeaderNamesWhenSupported(string bucket, string key, long contentLength, string checksumSha256Base64)
    {
        // Local presign only (SigV4 query signing makes no request); same hardened config except the checksum mode.
        var config = HardenedConfig(_transport);
        config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_SUPPORTED;
        using var presigner = new AmazonS3Client(ExplicitCredentials.Require(_credentials), config);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = bucket, Key = key, Verb = HttpVerb.PUT, Expires = DateTime.UtcNow.AddMinutes(1), Protocol = Protocol.HTTPS,
        };
        request.Headers["Content-Length"] = contentLength.ToString(CultureInfo.InvariantCulture);
        request.Headers["x-amz-checksum-sha256"] = checksumSha256Base64;
        return GrantTamper.SignedHeaderNames(new Uri(presigner.GetPreSignedURL(request)));
    }

    public Task<ProviderResponse> ListObjectsAsync(string bucket, string prefix, CancellationToken ct) => Guard(async () =>
    {
        await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, Prefix = prefix, MaxKeys = 1, ExpectedBucketOwner = _owner }, ct);
        return ProviderResponse.Ok();
    }, r => r);

    public Task<(ProviderResponse Response, IReadOnlyList<string>? Names)> ListBucketsAsync(string namePrefix, CancellationToken ct) => Guard(async () =>
    {
        var r = await _client.ListBucketsAsync(new ListBucketsRequest { Prefix = namePrefix }, ct);
        IReadOnlyList<string> names = (r.Buckets ?? []).Select(b => b.BucketName).Where(n => n.StartsWith(namePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        return (ProviderResponse.Ok(), (IReadOnlyList<string>?)names);
    }, r => (r, (IReadOnlyList<string>?)null));

    public Task<ProviderResponse> DeleteVersionAsync(string bucket, string key, string versionId, CancellationToken ct) => Guard(async () =>
    {
        var r = await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = key, VersionId = versionId, ExpectedBucketOwner = _owner }, ct);
        return ProviderResponse.Ok((int)r.HttpStatusCode);
    }, r => r);

    public Task<ProviderResponse> DeleteLatestAsync(string bucket, string key, CancellationToken ct) => Guard(async () =>
    {
        var r = await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = key, ExpectedBucketOwner = _owner }, ct);
        return ProviderResponse.Ok((int)r.HttpStatusCode);
    }, r => r);

    public Task<ProviderResponse> PutVersionTagsAsync(string bucket, string key, string versionId, IReadOnlyDictionary<string, string> tags, CancellationToken ct) => Guard(async () =>
    {
        await _client.PutObjectTaggingAsync(new PutObjectTaggingRequest
        {
            BucketName = bucket,
            Key = key,
            VersionId = versionId,
            ExpectedBucketOwner = _owner,
            Tagging = new Tagging { TagSet = tags.Select(t => new Tag { Key = t.Key, Value = t.Value }).ToList() },
        }, ct);
        return ProviderResponse.Ok();
    }, r => r);

    public Task<TagResult> GetVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct) => Guard(async () =>
    {
        var r = await _client.GetObjectTaggingAsync(new GetObjectTaggingRequest { BucketName = bucket, Key = key, VersionId = versionId, ExpectedBucketOwner = _owner }, ct);
        IReadOnlyDictionary<string, string> tags = (r.Tagging ?? []).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);
        return new TagResult(ProviderResponse.Ok(), tags);
    }, r => new TagResult(r, null));

    public Task<ProviderResponse> DeleteVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct) => Guard(async () =>
    {
        await _client.DeleteObjectTaggingAsync(new DeleteObjectTaggingRequest { BucketName = bucket, Key = key, VersionId = versionId, ExpectedBucketOwner = _owner }, ct);
        return ProviderResponse.Ok();
    }, r => r);

    public Task<PutResult> CopyVersionAsync(string sourceBucket, string sourceKey, string sourceVersionId, string destinationBucket, string destinationKey, CancellationToken ct) => Guard(async () =>
    {
        var r = await _client.CopyObjectAsync(new CopyObjectRequest
        {
            SourceBucket = sourceBucket,
            SourceKey = sourceKey,
            SourceVersionId = sourceVersionId,
            DestinationBucket = destinationBucket,
            DestinationKey = destinationKey,
            ExpectedBucketOwner = _owner,
            ExpectedSourceBucketOwner = _owner,
            TaggingDirective = TaggingDirective.REPLACE,
            TagSet = [],
            ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
        }, ct);
        return new PutResult(ProviderResponse.Ok((int)r.HttpStatusCode), r.VersionId, r.ChecksumSHA256);
    }, r => new PutResult(r, null));

    public Task<ConfigResult> GetBucketConfigAsync(string bucket, BucketConfigKind kind, CancellationToken ct) => Guard(async () =>
    {
        object? projection = kind switch
        {
            BucketConfigKind.Policy => (await _client.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)).Policy,
            BucketConfigKind.Versioning => Versioning(await _client.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)),
            BucketConfigKind.Encryption => Encryption(await _client.GetBucketEncryptionAsync(new GetBucketEncryptionRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)),
            BucketConfigKind.PublicAccessBlock => PublicAccess(await _client.GetPublicAccessBlockAsync(new GetPublicAccessBlockRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)),
            BucketConfigKind.OwnershipControls => Ownership(await _client.GetBucketOwnershipControlsAsync(new GetBucketOwnershipControlsRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)),
            BucketConfigKind.Cors => Cors(await _client.GetCORSConfigurationAsync(new GetCORSConfigurationRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)),
            BucketConfigKind.Lifecycle => Lifecycle(await _client.GetLifecycleConfigurationAsync(new GetLifecycleConfigurationRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)),
            BucketConfigKind.Tags => (await _client.GetBucketTaggingAsync(new GetBucketTaggingRequest { BucketName = bucket, ExpectedBucketOwner = _owner }, ct)).TagSet?
                .OrderBy(t => t.Key, StringComparer.Ordinal).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var json = projection switch
        {
            null => null,
            string s => Manifest.CanonicalJson.Canonicalize(s),
            _ => Manifest.CanonicalJson.Canonicalize(JsonSerializer.Serialize(projection)),
        };
        return new ConfigResult(ProviderResponse.Ok(), json);
    }, r => new ConfigResult(r, null));

    public SensitiveGrant PresignBoundPut(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime) =>
        BoundPut(bucket, key, contentLength, checksumSha256Base64, lifetime, TimeSpan.FromMinutes(15));

    public SensitiveGrant PresignBoundPutForAgeBoundTest(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime) =>
        BoundPut(bucket, key, contentLength, checksumSha256Base64, lifetime, TimeSpan.FromMinutes(20));

    public SensitiveGrant PresignVersionGetForAgeBoundTest(string bucket, string key, string versionId, TimeSpan lifetime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lifetime, TimeSpan.FromMinutes(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lifetime, TimeSpan.FromMinutes(10));
        var expires = DateTimeOffset.UtcNow.Add(lifetime);
        var request = new GetPreSignedUrlRequest { BucketName = bucket, Key = key, VersionId = versionId, Verb = HttpVerb.GET, Expires = expires.UtcDateTime, Protocol = Protocol.HTTPS };
        return Checked(new Uri(_client.GetPreSignedURL(request)), "GET", expires);
    }

    private SensitiveGrant BoundPut(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime, TimeSpan max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lifetime, max);
        var expires = DateTimeOffset.UtcNow.Add(lifetime);
        var request = new GetPreSignedUrlRequest { BucketName = bucket, Key = key, Verb = HttpVerb.PUT, Expires = expires.UtcDateTime, Protocol = Protocol.HTTPS };
        request.Headers["Content-Length"] = contentLength.ToString(CultureInfo.InvariantCulture);
        request.Headers["x-amz-checksum-sha256"] = checksumSha256Base64;
        return Checked(new Uri(_client.GetPreSignedURL(request)), "PUT", expires);
    }

    public SensitiveGrant PresignLatestGetForMarkerCheck(string bucket, string key, TimeSpan lifetime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lifetime, TimeSpan.FromMinutes(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lifetime, TimeSpan.FromMinutes(5));
        var expires = DateTimeOffset.UtcNow.Add(lifetime);
        var request = new GetPreSignedUrlRequest { BucketName = bucket, Key = key, Verb = HttpVerb.GET, Expires = expires.UtcDateTime, Protocol = Protocol.HTTPS };
        return Checked(new Uri(_client.GetPreSignedURL(request)), "GET", expires);
    }

    public SensitiveGrant PresignVersionGet(string bucket, string key, string versionId, TimeSpan lifetime, string? contentDisposition, string? cacheControl)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lifetime, TimeSpan.FromMinutes(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lifetime, TimeSpan.FromMinutes(5));
        var expires = DateTimeOffset.UtcNow.Add(lifetime);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = bucket, Key = key, VersionId = versionId, Verb = HttpVerb.GET, Expires = expires.UtcDateTime, Protocol = Protocol.HTTPS,
        };
        if (contentDisposition is not null)
        {
            request.ResponseHeaderOverrides.ContentDisposition = contentDisposition;
        }

        if (cacheControl is not null)
        {
            request.ResponseHeaderOverrides.CacheControl = cacheControl;
        }

        return Checked(new Uri(_client.GetPreSignedURL(request)), "GET", expires);
    }

    public async Task<GrantResponse> SendGrantAsync(SensitiveGrant grant, GrantRequest request, CancellationToken ct)
    {
        Uri url;
        try
        {
            url = GrantTamper.Apply(grant.Url, request.Mutation, request.MutationValue, request.CredentialDonor?.Url);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            return new GrantResponse(ProviderResponse.NotAttempted, null, null, null, null, null);
        }

        if (!IsRunHost(url))
        {
            return new GrantResponse(ProviderResponse.NotAttempted, null, null, null, null, null);
        }

        using var message = new HttpRequestMessage(request.MethodOverride ?? new HttpMethod(grant.Method), url);
        if (request.Body is not null)
        {
            HttpContent content = request.BodyMode == BodyMode.Chunked
                ? new StreamContent(new MemoryStream(request.Body, writable: false))
                : new ByteArrayContent(request.Body);
            message.Content = content;
            if (request.BodyMode == BodyMode.Chunked)
            {
                message.Headers.TransferEncodingChunked = true;
            }
        }

        foreach (var (name, value) in request.ExtraHeaders ?? new Dictionary<string, string>())
        {
            if (!message.Headers.TryAddWithoutValidation(name, value))
            {
                message.Content ??= new ByteArrayContent([]);
                message.Content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return await SendRawAsync(message, ct);
    }

    public async Task<ProviderResponse> AnonymousAsync(HttpMethod method, string bucket, string? key, CancellationToken ct)
    {
        var url = new Uri($"https://{bucket}.s3.{HarnessConstants.Region}.amazonaws.com/{(key is null ? string.Empty : Uri.EscapeDataString(key).Replace("%2F", "/", StringComparison.Ordinal))}");
        if (!IsRunHost(url))
        {
            return ProviderResponse.NotAttempted;
        }

        using var message = new HttpRequestMessage(method, url);
        if (method == HttpMethod.Put)
        {
            message.Content = new ByteArrayContent("anonymous"u8.ToArray());
        }

        return (await SendRawAsync(message, ct)).Response;
    }

    private static async Task<GrantResponse> SendRawAsync(HttpRequestMessage message, CancellationToken ct)
    {
        try
        {
            using var response = await Raw.SendAsync(message, HttpCompletionOption.ResponseContentRead, ct);
            var body = message.Method == HttpMethod.Head ? [] : await response.Content.ReadAsByteArrayAsync(ct);
            string? Header(string name) =>
                response.Headers.TryGetValues(name, out var v) || response.Content.Headers.TryGetValues(name, out v) ? v.FirstOrDefault() : null;
            if (response.IsSuccessStatusCode)
            {
                return new GrantResponse(ProviderResponse.Ok((int)response.StatusCode), body.LongLength, Header("x-amz-version-id"),
                    Header("Content-Disposition"), Header("Cache-Control"), Header("X-Content-Type-Options"));
            }

            var text = System.Text.Encoding.UTF8.GetString(body);
            var code = CodeElement().Match(text) is { Success: true } c ? c.Groups[1].Value : null;
            var messageText = MessageElement().Match(text) is { Success: true } m ? m.Groups[1].Value : null;
            var marker = Header("x-amz-delete-marker") is { } dm ? string.Equals(dm, "true", StringComparison.OrdinalIgnoreCase) : (bool?)null;
            return new GrantResponse(RemoteErrorClassifier.FromProviderError((int)response.StatusCode, code, messageText), null, null, null, null, null, marker);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or System.Security.Authentication.AuthenticationException)
        {
            return new GrantResponse(RemoteErrorClassifier.FromException(ex), null, null, null, null, null);
        }
    }

    private static async Task<T> Guard<T>(Func<Task<T>> call, Func<ProviderResponse, T> onError)
    {
        try
        {
            return await call();
        }
        catch (AmazonS3Exception ex)
        {
            return onError(RemoteErrorClassifier.FromProviderError((int)ex.StatusCode, ex.ErrorCode, ex.Message));
        }
        catch (AmazonServiceException ex) when (ex.InnerException is not null)
        {
            return onError(RemoteErrorClassifier.FromException(ex.InnerException));
        }
        catch (AmazonServiceException ex)
        {
            return onError(RemoteErrorClassifier.FromProviderError((int)ex.StatusCode, ex.ErrorCode, ex.Message));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or AmazonClientException)
        {
            return onError(RemoteErrorClassifier.FromException(ex));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            // Malformed provider documents or SDK validation failures: never evidence, never rethrown unsanitized.
            return onError(ProviderResponse.Infrastructure(ResponseKind.UnexpectedResponse));
        }
    }

    /// <summary>An HTTPS AWS S3 URL in eu-central-1 whose host is one of the three manifest buckets.</summary>
    private bool IsRunHost(Uri url) => TargetValidator.IsAllowedS3RequestUri(url) && _hosts.Contains(url.Host);

    private SensitiveGrant Checked(Uri url, string method, DateTimeOffset expires) =>
        IsRunHost(url)
            ? new SensitiveGrant(url, method, expires)
            : throw new InvalidOperationException("presigned URL is not a manifest-bucket HTTPS S3 URL in eu-central-1");

    private static object Versioning(GetBucketVersioningResponse r) =>
        new { status = r.VersioningConfig?.Status?.Value, mfaDelete = r.VersioningConfig?.EnableMfaDelete };

    private static object Encryption(GetBucketEncryptionResponse r) =>
        new
        {
            rules = (r.ServerSideEncryptionConfiguration?.ServerSideEncryptionRules ?? []).Select(rule => new
            {
                sseAlgorithm = rule.ServerSideEncryptionByDefault?.ServerSideEncryptionAlgorithm?.Value,
                kmsMasterKeyId = rule.ServerSideEncryptionByDefault?.ServerSideEncryptionKeyManagementServiceKeyId,
                bucketKeyEnabled = rule.BucketKeyEnabled,
            }).ToList(),
        };

    private static object PublicAccess(GetPublicAccessBlockResponse r) =>
        new
        {
            blockPublicAcls = r.PublicAccessBlockConfiguration?.BlockPublicAcls,
            ignorePublicAcls = r.PublicAccessBlockConfiguration?.IgnorePublicAcls,
            blockPublicPolicy = r.PublicAccessBlockConfiguration?.BlockPublicPolicy,
            restrictPublicBuckets = r.PublicAccessBlockConfiguration?.RestrictPublicBuckets,
        };

    private static object Ownership(GetBucketOwnershipControlsResponse r) =>
        new { rules = (r.OwnershipControls?.Rules ?? []).Select(x => x.ObjectOwnership?.Value).ToList() };

    private static object? Cors(GetCORSConfigurationResponse r) =>
        r.Configuration?.Rules is not { Count: > 0 } rules
            ? null
            : new
            {
                rules = rules.Select(x => new
                {
                    allowedOrigins = x.AllowedOrigins ?? [],
                    allowedMethods = x.AllowedMethods ?? [],
                    allowedHeaders = x.AllowedHeaders ?? [],
                    exposeHeaders = x.ExposeHeaders ?? [],
                    maxAgeSeconds = x.MaxAgeSeconds,
                }).ToList(),
            };

    private static object Lifecycle(GetLifecycleConfigurationResponse r) =>
        new
        {
            rules = (r.Configuration?.Rules ?? []).OrderBy(x => x.Id, StringComparer.Ordinal).Select(x => new
            {
                id = x.Id,
                status = x.Status?.Value,
                prefix = x.Filter?.Prefix,
                expirationDays = x.Expiration?.Days,
                noncurrentDays = x.NoncurrentVersionExpiration?.NoncurrentDays,
                abortMultipartDays = x.AbortIncompleteMultipartUpload?.DaysAfterInitiation,
            }).ToList(),
        };

    [GeneratedRegex("<Code>([^<]+)</Code>")]
    private static partial Regex CodeElement();

    [GeneratedRegex("<Message>([^<]*)</Message>")]
    private static partial Regex MessageElement();
}
