using System.Text.Json;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Results;

namespace DocRelay.Spikes.StorageRemote.Execution;

/// <summary>
/// X-03 (bucket configuration) and the S3 half of X-05 (bucket inventory), read through the observer role only.
/// Configuration documents are compared as SHA-256 of their canonical JSON (or of the harness projection for
/// typed configurations; README "configuration projections"). Any difference fails the gate: changed
/// configuration is never accepted silently.
/// </summary>
public static class StorageInspector
{
    private static readonly (BucketConfigKind Kind, Func<BucketConfigurationHashes, string?> Expected)[] HashedKinds =
    [
        (BucketConfigKind.Policy, h => h.Policy),
        (BucketConfigKind.Lifecycle, h => h.Lifecycle),
        (BucketConfigKind.Encryption, h => h.Encryption),
        (BucketConfigKind.PublicAccessBlock, h => h.PublicAccessBlock),
        (BucketConfigKind.OwnershipControls, h => h.OwnershipControls),
        (BucketConfigKind.Cors, h => h.Cors),
    ];

    public static async Task<InspectionResult> VerifyBucketsAsync(IS3Port observer, ResourceManifest manifest, CancellationToken ct)
    {
        if (observer.Identity != RoleAlias.Obs)
        {
            return InspectionResult.Fail("bucket inspection must use the observer role");
        }

        foreach (var bucket in manifest.Buckets.OrderBy(b => b.LogicalName, StringComparer.Ordinal))
        {
            var versioning = await observer.GetBucketConfigAsync(bucket.Name, BucketConfigKind.Versioning, ct);
            if (!IsEnabledVersioning(versioning))
            {
                return Problem(versioning.Response, $"bucket {bucket.LogicalName}: versioning is not Enabled or unreadable");
            }

            var tags = await observer.GetBucketConfigAsync(bucket.Name, BucketConfigKind.Tags, ct);
            if (!HasRunTags(tags, manifest.RunId))
            {
                return Problem(tags.Response, $"bucket {bucket.LogicalName}: run tags missing or unreadable");
            }

            foreach (var (kind, expected) in HashedKinds)
            {
                var actual = await observer.GetBucketConfigAsync(bucket.Name, kind, ct);
                var want = expected(bucket.ConfigurationHashes);
                if (want is null)
                {
                    // CORS must be absent: a provider "no such configuration" (404) or an empty projection.
                    var absent = (actual.Response.Kind == ResponseKind.ProviderError && actual.Response.HttpStatus == 404)
                        || (actual.Response.Kind == ResponseKind.Success && actual.CanonicalJson is null);
                    if (!absent)
                    {
                        return Problem(actual.Response, $"bucket {bucket.LogicalName}: {kind} must be absent");
                    }

                    continue;
                }

                if (actual.Response.Kind != ResponseKind.Success || actual.CanonicalJson is null)
                {
                    return Problem(actual.Response, $"bucket {bucket.LogicalName}: {kind} unreadable");
                }

                if (!string.Equals(CanonicalJson.Sha256Hex(actual.CanonicalJson), want, StringComparison.Ordinal))
                {
                    return InspectionResult.Fail($"bucket {bucket.LogicalName}: {kind} differs from the reviewed configuration");
                }
            }
        }

        return InspectionResult.Pass("all manifest buckets match the reviewed configuration");
    }

    public static async Task<InspectionResult> VerifyBucketListingAsync(IS3Port observer, ResourceManifest manifest, CancellationToken ct)
    {
        var prefix = $"drtest-{manifest.RunId}-";
        var (response, names) = await observer.ListBucketsAsync(prefix, ct);
        if (response.Kind != ResponseKind.Success || names is null)
        {
            return Problem(response, "bucket listing unreadable");
        }

        var expected = manifest.Buckets.Select(b => b.Name).Order(StringComparer.Ordinal).ToList();
        return names.SequenceEqual(expected, StringComparer.Ordinal)
            ? InspectionResult.Pass("run bucket set equals the manifest")
            : InspectionResult.Fail($"run bucket set differs from the manifest ({names.Count} found, {expected.Count} expected)");
    }

    private static bool IsEnabledVersioning(ConfigResult r)
    {
        if (r.Response.Kind != ResponseKind.Success || r.CanonicalJson is null)
        {
            return false;
        }

        using var doc = JsonDocument.Parse(r.CanonicalJson);
        return doc.RootElement.TryGetProperty("status", out var status) && status.GetString() == "Enabled";
    }

    private static bool HasRunTags(ConfigResult r, string runId)
    {
        if (r.Response.Kind != ResponseKind.Success || r.CanonicalJson is null)
        {
            return false;
        }

        var tags = JsonSerializer.Deserialize<Dictionary<string, string>>(r.CanonicalJson) ?? [];
        return tags.TryGetValue(HarnessConstants.RunIdTagKey, out var run) && run == runId
            && tags.TryGetValue(HarnessConstants.PurposeTagKey, out var purpose) && purpose == HarnessConstants.PurposeTagValue;
    }

    private static InspectionResult Problem(ProviderResponse response, string reason) =>
        RemoteErrorClassifier.IsInfrastructure(response)
            ? InspectionResult.Fail($"{reason} (infrastructure outcome {response.Kind}; not evidence)")
            : InspectionResult.Fail(reason);
}
