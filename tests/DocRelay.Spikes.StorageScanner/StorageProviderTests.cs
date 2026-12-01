using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using DocRelay.Spikes.StorageScanner.Fixtures;

[assembly: AssemblyFixture(typeof(SeaweedFsFixture))]

namespace DocRelay.Spikes.StorageScanner;

/// <summary>Provider feature tests (SAD §08 "use provider feature test") against the real local emulator.</summary>
public sealed class StorageProviderTests(SeaweedFsFixture storage)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Both_buckets_have_versioning_enabled()
    {
        using var admin = storage.Client(storage.Admin);
        foreach (var bucket in new[] { SeaweedFsFixture.StagingBucket, SeaweedFsFixture.CleanBucket })
        {
            var versioning = await admin.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = bucket }, _ct);
            Assert.Equal(VersionStatus.Enabled, versioning.VersioningConfig.Status);
        }
    }

    [Fact]
    public async Task A_write_returns_a_concrete_version_id_and_head_and_get_report_it()
    {
        using var admin = storage.Client(storage.Admin);
        var key = $"ws/{Guid.NewGuid():N}/probe-{Guid.NewGuid():N}";
        var put = await admin.PutObjectAsync(new PutObjectRequest { BucketName = SeaweedFsFixture.StagingBucket, Key = key, ContentBody = "synthetic" }, _ct);
        Assert.False(string.IsNullOrEmpty(put.VersionId));
        Assert.NotEqual("null", put.VersionId);
        var head = await admin.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = SeaweedFsFixture.StagingBucket, Key = key, VersionId = put.VersionId }, _ct);
        Assert.Equal(put.VersionId, head.VersionId);
    }

    [Fact]
    public async Task The_s3_port_is_published_on_loopback_only_and_internal_ports_are_not_published()
    {
        var psi = new System.Diagnostics.ProcessStartInfo("docker", ["inspect", storage.ContainerId]) { RedirectStandardOutput = true };
        using var process = System.Diagnostics.Process.Start(psi)!;
        using var doc = System.Text.Json.JsonDocument.Parse(await process.StandardOutput.ReadToEndAsync(_ct));
        await process.WaitForExitAsync(_ct);
        var bindings = doc.RootElement[0].GetProperty("HostConfig").GetProperty("PortBindings").EnumerateObject().ToList();
        Assert.Equal(["8333/tcp"], bindings.Select(b => b.Name));
        Assert.All(bindings.SelectMany(b => b.Value.EnumerateArray()), b => Assert.Equal("127.0.0.1", b.GetProperty("HostIp").GetString()));
    }

    [Fact]
    public async Task Anonymous_requests_are_denied()
    {
        using var admin = storage.Client(storage.Admin);
        var key = $"ws/{Guid.NewGuid():N}/{Guid.NewGuid():N}";
        await admin.PutObjectAsync(new PutObjectRequest { BucketName = SeaweedFsFixture.StagingBucket, Key = key, ContentBody = "synthetic" }, _ct);
        using var http = new HttpClient();
        foreach (var url in new[] { storage.StagingUrl(key), $"{storage.ServiceUrl}/{SeaweedFsFixture.StagingBucket}", $"{storage.ServiceUrl}/{SeaweedFsFixture.CleanBucket}", storage.ServiceUrl + "/" })
        {
            using var response = await http.GetAsync(url, _ct);
            Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"{response.StatusCode} for anonymous GET");
        }
        using var overwrite = new StringContent("overwrite");
        using var anonymousPut = await http.PutAsync(storage.StagingUrl(key), overwrite, _ct);
        Assert.True(anonymousPut.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"{anonymousPut.StatusCode} for anonymous PUT");
    }
}
