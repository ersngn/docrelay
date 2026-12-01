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
    private const int S3Port = 8333;

    public StorageCredentials Admin { get; } = StorageCredentials.Random("admin");

    /// <summary>Signs upload grants: PutObject on staging only. Cannot read unscanned objects (SAD §08).</summary>
    public StorageCredentials UploadSigner { get; } = StorageCredentials.Random("upload-signer");

    /// <summary>Scanner-side reader: GetObject/HeadObject on staging only, never on clean.</summary>
    public StorageCredentials ScanReader { get; } = StorageCredentials.Random("scan-reader");

    /// <summary>Promotion writer: write and read-back on clean only.</summary>
    public StorageCredentials Promoter { get; } = StorageCredentials.Random("promoter");

    /// <summary>Signs download grants on clean only.</summary>
    public StorageCredentials DownloadSigner { get; } = StorageCredentials.Random("download-signer");

    private readonly IContainer _container;

    public SeaweedFsFixture()
    {
        _container = new ContainerBuilder(Image)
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
    }

    public string ContainerId => _container.Id;

    public string ServiceUrl => $"http://127.0.0.1:{_container.GetMappedPublicPort(S3Port)}";

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        using var admin = Client(Admin);
        // The S3 gateway accepts TCP before the filer is ready; retry bucket creation briefly.
        foreach (var bucket in new[] { StagingBucket, CleanBucket })
        {
            await RetryAsync(() => admin.PutBucketAsync(new PutBucketRequest { BucketName = bucket }));
            await admin.PutBucketVersioningAsync(new PutBucketVersioningRequest
            {
                BucketName = bucket,
                VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
            });
        }
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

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
                Identity(ScanReader, $"Read:{StagingBucket}"),
                Identity(Promoter, $"Write:{CleanBucket}", $"Read:{CleanBucket}"),
                Identity(DownloadSigner, $"Read:{CleanBucket}"),
            },
        });
    }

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
