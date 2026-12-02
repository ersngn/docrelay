using DocRelay.Tests.Shared;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace DocRelay.Spikes.StorageScanner.Fixtures;

/// <summary>
/// Disposable local S3-compatible storage for the D01-T01 spike: SeaweedFS (Apache-2.0), pinned by digest.
/// A local test candidate only, not a production provider choice (D-02 / D01-T03).
/// <list type="bullet">
/// <item>Two private buckets, staging and clean, both with versioning enabled. There is no anonymous identity.</item>
/// <item>Every runtime role has its own random synthetic credentials, scoped to one bucket and action.
/// The admin identity only creates buckets and enables versioning.</item>
/// <item>The config is copied into the container; there are no host mounts. Only S3 is published, on loopback.
/// The container otherwise runs with image defaults (not hardened): a disposable local emulator, not evidence
/// about production hardening. Its internal master/volume/filer ports are unauthenticated (no JWT config).</item>
/// </list>
/// </summary>
public sealed class SeaweedFsFixture : IAsyncLifetime
{
    public const string Image = "chrislusf/seaweedfs:4.56@sha256:01e431db4f26c46be5c9a038e52931e7a067066b4d1fa3cbf08f720481f8466d";
    public const string StagingBucket = "docrelay-staging";
    public const string CleanBucket = "docrelay-clean";

    /// <summary>D01-T02: an empty, admin-created bucket used only to test bucket-level permissions (delete, versioning, policy).</summary>
    public const string ProbeBucket = "docrelay-iam-probe";

    /// <summary>
    /// D01-T02: the only browser origin allowed by the staging bucket's CORS rule. Synthetic app origins are
    /// served on 127.0.0.1 with ports chosen per run (no fixed-port collisions between worktrees). They share
    /// the HOST with the storage endpoint, which is the strongest case for cookie leakage tests.
    /// </summary>
    public string AllowedOrigin { get; } = $"http://127.0.0.1:{FreePort()}";

    /// <summary>D01-T02: a non-routable origin used to give the clean bucket a CORS rule that matches no browser.</summary>
    public const string NoBrowserOrigin = "https://no-browser-access.invalid";

    /// <summary>D01-T02: a synthetic origin that is NOT allowed.</summary>
    public string DisallowedOrigin { get; } = $"http://127.0.0.1:{FreePort()}";

    /// <summary>D01-T02: a versioned bucket with a CORS rule, used only by the own-bucket configuration tests.</summary>
    public const string OwnBucket = "docrelay-iam-own";

    /// <summary>D01-T02: synthetic workspaces for prefix-scoped credentials (ws/{id:N}/...).</summary>
    public static readonly Guid WorkspaceA = Guid.Parse("0a0a0a0a-0000-4000-8000-00000000000a");
    public static readonly Guid WorkspaceB = Guid.Parse("0b0b0b0b-0000-4000-8000-00000000000b");
    private const int S3Port = 8333;

    public StorageCredentials Admin { get; } = StorageCredentials.Random("admin");

    /// <summary>Signs upload grants: PutObject on staging only. Cannot read unscanned objects (SAD §08).</summary>
    public StorageCredentials UploadSigner { get; } = StorageCredentials.Random("upload-signer");

    /// <summary>
    /// D01-T02 fixture-only: a SECOND upload signer with the same independent PUT rights on staging, used to show
    /// that swapping the credential component of a signed grant fails because of the signature, not permissions.
    /// </summary>
    public StorageCredentials AlternateUploadSigner { get; } = StorageCredentials.Random("upload-signer-2");

    /// <summary>Scanner-side reader: GetObject/HeadObject on staging only, never on clean.</summary>
    public StorageCredentials ScanReader { get; } = StorageCredentials.Random("scan-reader");

    /// <summary>Promotion writer: write and read-back on clean only.</summary>
    public StorageCredentials Promoter { get; } = StorageCredentials.Random("promoter");

    /// <summary>Signs download grants on clean only.</summary>
    public StorageCredentials DownloadSigner { get; } = StorageCredentials.Random("download-signer");

    /// <summary>D01-T02: staging credentials scoped to workspace A's prefix only (read, write, list).</summary>
    public StorageCredentials WorkspaceAReader { get; } = StorageCredentials.Random("ws-a-reader");

    public StorageCredentials WorkspaceAWriter { get; } = StorageCredentials.Random("ws-a-writer");

    public StorageCredentials WorkspaceALister { get; } = StorageCredentials.Random("ws-a-lister");

    /// <summary>D01-T02 fixture-only: Write on the probe bucket, used to characterise bucket-policy principal matching.</summary>
    public StorageCredentials ProbeWriter { get; } = StorageCredentials.Random("probe-writer");

    /// <summary>
    /// D01-T02 fixture-only: identities with exactly the runtime scope shapes (<c>Write:bucket</c>,
    /// <c>Read:bucket</c>) on their OWN dedicated bucket, to test what a runtime identity can do to the
    /// configuration of its own bucket without touching the shared buckets other tests use.
    /// </summary>
    public StorageCredentials OwnWriter { get; } = StorageCredentials.Random("own-writer");

    public StorageCredentials OwnReader { get; } = StorageCredentials.Random("own-reader");

    public static string PrefixOf(Guid workspace) => $"ws/{workspace:N}/";

    /// <summary>Every runtime (non-admin) identity, for negative matrices.</summary>
    public IReadOnlyList<StorageCredentials> RuntimeIdentities => [UploadSigner, ScanReader, Promoter, DownloadSigner];

    private IContainer _container = null!;

    /// <summary>Builds a NEW container instance (a failed start is never reused; see tests/Shared).</summary>
    private IContainer BuildContainer() =>
        new ContainerBuilder(Image)
            .WithCommand("server", "-dir=/data", "-s3", $"-s3.port={S3Port}", "-s3.config=/etc/seaweedfs/s3.json", "-volume.max=32", "-master.volumeSizeLimitMB=64")
            // Each bucket is a SeaweedFS collection that grows several volumes at once; too few volume slots
            // starves the second bucket ("no writable volumes", HTTP 500). Volumes grow on demand.
            .WithResourceMapping(Encoding.UTF8.GetBytes(BuildIdentityConfig()), FilePath.Of("/etc/seaweedfs/s3.json"))
            .WithPortBinding(S3Port, assignRandomHostPort: true)
            .WithCreateParameterModifier(parameters =>
            {
                // Publish S3 on loopback only. Master/volume/filer ports are never published.
                foreach (var binding in (parameters.HostConfig?.PortBindings ?? new Dictionary<string, IList<Docker.DotNet.Models.PortBinding>>()).Values.SelectMany(b => b))
                {
                    binding.HostIP = "127.0.0.1";
                }
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(S3Port))
            .Build();

    public string ContainerId => _container.Id;

    public string ServiceUrl => $"http://127.0.0.1:{_container.GetMappedPublicPort(S3Port)}";

    public async ValueTask InitializeAsync()
    {
        _container = await TransientPortPublicationRetry.StartAsync("SeaweedFS", BuildContainer, c => c.StartAsync());
        using var admin = Client(Admin);
        await ConfigureAsync(admin);
    }

    private async Task ConfigureAsync(AmazonS3Client admin)
    {
        // The S3 gateway accepts TCP before the filer is ready; retry bucket creation briefly.
        await EnsureBucketAsync(admin, ProbeBucket);
        await EnsureBucketAsync(admin, OwnBucket);
        foreach (var bucket in new[] { StagingBucket, CleanBucket, OwnBucket })
        {
            await EnsureBucketAsync(admin, bucket);
            await admin.PutBucketVersioningAsync(new PutBucketVersioningRequest
            {
                BucketName = bucket,
                VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
            });
        }

        // D01-T02 least privilege. SeaweedFS identity actions are coarse ("Write" also allows DeleteObject and
        // DeleteObjectVersion), so deletes are denied per runtime principal with bucket policies. SeaweedFS only
        // honours the ARN principal form arn:aws:iam::000000000000:user/{identity}; a bare name or access key in
        // Principal is silently ignored (characterised in IamMatrixTests).
        await admin.PutBucketPolicyAsync(new PutBucketPolicyRequest { BucketName = StagingBucket, Policy = DenyDeletes(StagingBucket, UploadSigner, AlternateUploadSigner, ScanReader, WorkspaceAReader, WorkspaceAWriter, WorkspaceALister) });
        await admin.PutBucketPolicyAsync(new PutBucketPolicyRequest { BucketName = CleanBucket, Policy = DenyDeletes(CleanBucket, Promoter, DownloadSigner) });

        await admin.PutCORSConfigurationAsync(new PutCORSConfigurationRequest
        {
            BucketName = OwnBucket,
            Configuration = new CORSConfiguration { Rules = [new CORSRule { AllowedOrigins = [NoBrowserOrigin], AllowedMethods = ["GET"] }] },
        });

        // D01-T02 CORS: browsers upload to staging only, from one origin, with PUT (signed grant) or POST
        // (signed policy), sending at most the checksum and content-type headers, and reading only the
        // version id. Clean downloads are navigations (attachment), so clean must not be readable by scripts.
        // A bucket WITHOUT a CORS rule falls back to SeaweedFS's permissive global default (any origin), so clean
        // gets an explicit rule that matches no real origin (characterised in BrowserCorsTests).
        await admin.PutCORSConfigurationAsync(new PutCORSConfigurationRequest
        {
            BucketName = CleanBucket,
            Configuration = new CORSConfiguration { Rules = [new CORSRule { AllowedOrigins = [NoBrowserOrigin], AllowedMethods = ["GET"] }] },
        });
        await admin.PutCORSConfigurationAsync(new PutCORSConfigurationRequest
        {
            BucketName = StagingBucket,
            Configuration = new CORSConfiguration
            {
                Rules =
                [
                    new CORSRule
                    {
                        AllowedOrigins = [AllowedOrigin],
                        AllowedMethods = ["PUT", "POST"],
                        AllowedHeaders = ["content-type", "x-amz-checksum-sha256"],
                        ExposeHeaders = ["x-amz-version-id"],
                        MaxAgeSeconds = 0,
                    },
                ],
            },
        });
    }

    public async ValueTask DisposeAsync()
    {
        // Null when the container never started (the start error is what xUnit reports).
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    public AmazonS3Client Client(StorageCredentials credentials) => new(
        new BasicAWSCredentials(credentials.AccessKey, credentials.SecretKey),
        new AmazonS3Config
        {
            ServiceURL = ServiceUrl,
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            // The spike computes SHA-256 itself; avoid SDK-default trailing checksums the emulator may not parse.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            MaxErrorRetry = 0,
        });

    public string StagingUrl(string key) => $"{ServiceUrl}/{StagingBucket}/{key}";

    private string BuildIdentityConfig()
    {
        object Identity(StorageCredentials c, params string[] actions) => new
        {
            name = c.Name,
            credentials = new[] { new { accessKey = c.AccessKey, secretKey = c.SecretKey } },
            actions,
        };
        return JsonSerializer.Serialize(new
        {
            identities = new[]
            {
                Identity(Admin, "Admin", "Read", "Write", "List", "Tagging"),
                Identity(UploadSigner, $"Write:{StagingBucket}"),
                Identity(AlternateUploadSigner, $"Write:{StagingBucket}"),
                Identity(ScanReader, $"Read:{StagingBucket}"),
                Identity(Promoter, $"Write:{CleanBucket}", $"Read:{CleanBucket}"),
                Identity(DownloadSigner, $"Read:{CleanBucket}"),
                Identity(WorkspaceAReader, $"Read:{StagingBucket}/{PrefixOf(WorkspaceA)}*"),
                Identity(WorkspaceAWriter, $"Write:{StagingBucket}/{PrefixOf(WorkspaceA)}*"),
                Identity(WorkspaceALister, $"List:{StagingBucket}/{PrefixOf(WorkspaceA)}*"),
                Identity(ProbeWriter, $"Write:{ProbeBucket}"),
                Identity(OwnWriter, $"Write:{OwnBucket}"),
                Identity(OwnReader, $"Read:{OwnBucket}"),
            },
        });
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static string PrincipalArn(StorageCredentials identity) => $"arn:aws:iam::000000000000:user/{identity.Name}";

    private static string DenyDeletes(string bucket, params StorageCredentials[] principals) => JsonSerializer.Serialize(new
    {
        Version = "2012-10-17",
        Statement = new[]
        {
            new
            {
                Sid = "DenyRuntimeDeletes",
                Effect = "Deny",
                Principal = new { AWS = principals.Select(PrincipalArn).ToArray() },
                Action = new[] { "s3:DeleteObject", "s3:DeleteObjectVersion" },
                Resource = new[] { $"arn:aws:s3:::{bucket}/*" },
            },
        },
    });

    /// <summary>
    /// Creates a bucket, retrying while the S3 gateway is still starting (it accepts TCP before the filer is
    /// ready). A create that succeeded but whose answer was lost shows up as BucketAlreadyOwnedByYou: success.
    /// </summary>
    private static Task EnsureBucketAsync(AmazonS3Client admin, string bucket) => RetryAsync(async () =>
    {
        try
        {
            await admin.PutBucketAsync(new PutBucketRequest { BucketName = bucket });
        }
        catch (BucketAlreadyOwnedByYouException)
        {
        }
    });

    private static async Task RetryAsync(Func<Task> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (Exception) when (attempt < 40)
            {
                await Task.Delay(250);
            }
        }
    }
}

/// <summary>Synthetic, per-run credentials. Never real; never logged.</summary>
public sealed record StorageCredentials(string Name, string AccessKey, string SecretKey)
{
    public static StorageCredentials Random(string name) =>
        new(name, "SYN" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)), Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));

    public override string ToString() => $"StorageCredentials({Name}, redacted)";
}
