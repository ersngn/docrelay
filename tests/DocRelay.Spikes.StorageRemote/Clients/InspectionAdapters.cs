using Amazon.AccessAnalyzer;
using Amazon.AccessAnalyzer.Model;
using Amazon.IdentityManagement;
using Amazon.IdentityManagement.Model;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.ResourceGroupsTaggingAPI;
using Amazon.ResourceGroupsTaggingAPI.Model;
using Amazon.Runtime;
using Amazon.S3Control;
using Amazon.S3Control.Model;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Results;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>Supplies the credentials an inspector runs with (the observer role session, or the operator session
/// for IAM). Null means unavailable: the inspector reports BLOCKED and makes no request.</summary>
public delegate Task<AWSCredentials?> CredentialSupplier(CancellationToken ct);

/// <summary>Bounded pagination: a provider that never stops paginating is a failure, not an endless loop.</summary>
internal static class Paging
{
    public const int MaxPages = 50;
}

/// <summary>Hashing of policy documents exactly as the manifest records them (canonical JSON, SHA-256).</summary>
internal static class PolicyHash
{
    public static string? Of(string? document, bool urlEncoded)
    {
        if (string.IsNullOrEmpty(document))
        {
            return null;
        }

        try
        {
            return CanonicalJson.Sha256Hex(urlEncoded ? Uri.UnescapeDataString(document) : document);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or UriFormatException)
        {
            return null;
        }
    }

    public static bool SameMultiset(IEnumerable<string?> actual, IEnumerable<string> expected) =>
        actual.Select(a => a ?? "<unhashable>").Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal);
}

/// <summary>Key facts used by RV-29 (rotation) and X-04.</summary>
public sealed record KeyFacts(bool Enabled, bool RotationEnabled, bool InManifestAccount, bool SymmetricCustomerKey);

public interface IKeyFactsReader
{
    Task<(ProviderResponse Response, KeyFacts? Facts)> ReadKeyAsync(string keyArn, CancellationToken ct);
}

/// <summary>X-04 (observer): every manifest key is Enabled, a symmetric customer-managed AWS_KMS key in the
/// manifest account, single-Region, with rotation on, the run tags and the reviewed key-policy hash.</summary>
public sealed class KmsKeyInspector(CredentialSupplier observer, ControlPlane control, AwsTransport transport) : IKeyInspector, IKeyFactsReader
{
    public async Task<InspectionResult> VerifyKeysAsync(ResourceManifest manifest, CancellationToken ct)
    {
        var credentials = await observer(ct);
        if (credentials is null)
        {
            return InspectionResult.Blocked("observer session unavailable");
        }

        using var client = new AmazonKeyManagementServiceClient(ExplicitCredentials.Require(credentials), transport.Configure(new AmazonKeyManagementServiceConfig()));
        foreach (var key in manifest.Keys)
        {
            var problem = await CheckKeyAsync(client, manifest.AccountId, key, ct);
            if (problem is not null)
            {
                return InspectionResult.Fail($"key {key.LogicalName}: {problem}");
            }
        }

        return InspectionResult.Pass($"{manifest.Keys.Count} keys verified");
    }

    public async Task<(ProviderResponse Response, KeyFacts? Facts)> ReadKeyAsync(string keyArn, CancellationToken ct)
    {
        var credentials = await observer(ct);
        if (credentials is null)
        {
            return (ProviderResponse.NotAttempted, null);
        }

        using var client = new AmazonKeyManagementServiceClient(ExplicitCredentials.Require(credentials), transport.Configure(new AmazonKeyManagementServiceConfig()));
        var described = await control.CallAsync(true, t => client.DescribeKeyAsync(new DescribeKeyRequest { KeyId = keyArn }, t), ct);
        if (!described.Succeeded || described.Value!.KeyMetadata is not { } m)
        {
            return (described.Response, null);
        }

        var rotation = await control.CallAsync(true, t => client.GetKeyRotationStatusAsync(new GetKeyRotationStatusRequest { KeyId = keyArn }, t), ct);
        if (!rotation.Succeeded)
        {
            return (rotation.Response, null);
        }

        var accountFromArn = keyArn.Split(':') is { Length: > 4 } parts ? parts[4] : null;
        return (ProviderResponse.Ok(), new KeyFacts(
            m.KeyState == KeyState.Enabled,
            rotation.Value!.KeyRotationEnabled == true,
            m.AWSAccountId == accountFromArn,
            m.KeySpec == KeySpec.SYMMETRIC_DEFAULT && m.KeyManager == KeyManagerType.CUSTOMER));
    }

    private async Task<string?> CheckKeyAsync(AmazonKeyManagementServiceClient client, string account, ManifestKey key, CancellationToken ct)
    {
        var described = await control.CallAsync(true, t => client.DescribeKeyAsync(new DescribeKeyRequest { KeyId = key.Arn }, t), ct);
        if (!described.Succeeded || described.Value!.KeyMetadata is not { } m)
        {
            return $"DescribeKey did not succeed ({described.Response.Kind} {described.Response.ErrorCode})";
        }

        if (m.Arn != key.Arn || m.AWSAccountId != account)
        {
            return "key ARN or account differs from the manifest";
        }

        if (m.KeyState != KeyState.Enabled || m.KeyManager != KeyManagerType.CUSTOMER || m.KeySpec != KeySpec.SYMMETRIC_DEFAULT
            || m.KeyUsage != KeyUsageType.ENCRYPT_DECRYPT || m.Origin != OriginType.AWS_KMS || m.MultiRegion == true)
        {
            return "not an enabled, single-Region, symmetric customer-managed AWS_KMS key";
        }

        var rotation = await control.CallAsync(true, t => client.GetKeyRotationStatusAsync(new GetKeyRotationStatusRequest { KeyId = key.Arn }, t), ct);
        if (!rotation.Succeeded || rotation.Value!.KeyRotationEnabled != true)
        {
            return rotation.Succeeded ? "rotation is not enabled" : $"GetKeyRotationStatus did not succeed ({rotation.Response.Kind})";
        }

        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        string? marker = null;
        for (var page = 0; ; page++)
        {
            if (page == Paging.MaxPages)
            {
                return "ListResourceTags did not finish paginating";
            }

            var listed = await control.CallAsync(true, t => client.ListResourceTagsAsync(new ListResourceTagsRequest { KeyId = key.Arn, Marker = marker }, t), ct);
            if (!listed.Succeeded)
            {
                return $"ListResourceTags did not succeed ({listed.Response.Kind})";
            }

            foreach (var tag in listed.Value!.Tags ?? [])
            {
                tags[tag.TagKey] = tag.TagValue;
            }

            if (listed.Value.Truncated != true)
            {
                break;
            }

            marker = listed.Value.NextMarker;
        }

        if (key.Tags.Any(t => !tags.TryGetValue(t.Key, out var value) || value != t.Value))
        {
            return "run tags missing or different";
        }

        var policy = await control.CallAsync(true, t => client.GetKeyPolicyAsync(new GetKeyPolicyRequest { KeyId = key.Arn, PolicyName = "default" }, t), ct);
        if (!policy.Succeeded)
        {
            return $"GetKeyPolicy did not succeed ({policy.Response.Kind})";
        }

        return PolicyHash.Of(policy.Value!.Policy, urlEncoded: false) == key.KeyPolicyHash ? null : "key-policy hash differs from the manifest";
    }
}

/// <summary>X-06 (operator session H2, read-only IAM): the set of roles on <c>/drtest/</c> equals the manifest;
/// every manifest role has the expected ARN, path, permissions boundary, maximum session of 1 hour, trust-policy
/// hash, inline and attached policy hashes, and does NOT carry <c>drtest-stop</c>.</summary>
public sealed class IamRoleInspector(CredentialSupplier operatorSession, ControlPlane control, AwsTransport transport) : IRoleInspector
{
    public const string StopPolicyName = "drtest-stop";

    public async Task<InspectionResult> VerifyRolesAsync(ResourceManifest manifest, CancellationToken ct)
    {
        var credentials = await operatorSession(ct);
        if (credentials is null)
        {
            return InspectionResult.Blocked("operator session unavailable");
        }

        // IAM is a global service: its endpoint is iam.amazonaws.com whatever the configured Region.
        using var client = new AmazonIdentityManagementServiceClient(ExplicitCredentials.Require(credentials), transport.Configure(new AmazonIdentityManagementServiceConfig()));
        var listedRoles = new List<string>();
        string? marker = null;
        for (var page = 0; ; page++)
        {
            if (page == Paging.MaxPages)
            {
                return InspectionResult.Fail("ListRoles did not finish paginating");
            }

            var listed = await control.CallAsync(false, t => client.ListRolesAsync(new ListRolesRequest { PathPrefix = "/drtest/", Marker = marker }, t), ct);
            if (!listed.Succeeded)
            {
                return InspectionResult.Fail($"ListRoles did not succeed ({listed.Response.Kind} {listed.Response.ErrorCode})");
            }

            listedRoles.AddRange((listed.Value!.Roles ?? []).Select(r => r.Arn));
            if (listed.Value.IsTruncated != true)
            {
                break;
            }

            marker = listed.Value.Marker;
        }

        var expected = manifest.Roles.Select(r => r.Arn).ToHashSet(StringComparer.Ordinal);
        var unexpected = listedRoles.Count(arn => !expected.Contains(arn));
        var missing = expected.Count(arn => !listedRoles.Contains(arn));
        if (unexpected > 0 || missing > 0)
        {
            return InspectionResult.Fail($"/drtest/ roles differ from the manifest ({missing} missing, {unexpected} unexpected)");
        }

        foreach (var role in manifest.Roles)
        {
            var problem = await CheckRoleAsync(client, manifest.AccountId, role, ct);
            if (problem is not null)
            {
                return InspectionResult.Fail($"role {role.Alias}: {problem}");
            }
        }

        return InspectionResult.Pass($"{manifest.Roles.Count} roles verified");
    }

    private async Task<string?> CheckRoleAsync(AmazonIdentityManagementServiceClient client, string account, ManifestRole role, CancellationToken ct)
    {
        var roleName = role.Arn[(role.Arn.LastIndexOf('/') + 1)..];
        var got = await control.CallAsync(false, t => client.GetRoleAsync(new GetRoleRequest { RoleName = roleName }, t), ct);
        if (!got.Succeeded || got.Value!.Role is not { } r)
        {
            return $"GetRole did not succeed ({got.Response.Kind} {got.Response.ErrorCode})";
        }

        if (r.Arn != role.Arn || r.Path != "/drtest/")
        {
            return "ARN or path differs from the manifest";
        }

        if (r.PermissionsBoundary?.PermissionsBoundaryArn != $"arn:aws:iam::{account}:policy/{role.PermissionsBoundaryName}")
        {
            return "permissions boundary missing or different";
        }

        if (r.MaxSessionDuration is not (null or <= 3600))
        {
            return "maximum session duration exceeds 1 hour";
        }

        if (PolicyHash.Of(r.AssumeRolePolicyDocument, urlEncoded: true) != role.TrustPolicyHash)
        {
            return "trust-policy hash differs from the manifest";
        }

        var inline = new List<string?>();
        string? marker = null;
        for (var page = 0; ; page++)
        {
            if (page == Paging.MaxPages)
            {
                return "ListRolePolicies did not finish paginating";
            }

            var names = await control.CallAsync(false, t => client.ListRolePoliciesAsync(new ListRolePoliciesRequest { RoleName = roleName, Marker = marker }, t), ct);
            if (!names.Succeeded)
            {
                return $"ListRolePolicies did not succeed ({names.Response.Kind})";
            }

            foreach (var name in names.Value!.PolicyNames ?? [])
            {
                var doc = await control.CallAsync(false, t => client.GetRolePolicyAsync(new GetRolePolicyRequest { RoleName = roleName, PolicyName = name }, t), ct);
                if (!doc.Succeeded)
                {
                    return $"GetRolePolicy did not succeed ({doc.Response.Kind})";
                }

                inline.Add(PolicyHash.Of(doc.Value!.PolicyDocument, urlEncoded: true));
            }

            if (names.Value.IsTruncated != true)
            {
                break;
            }

            marker = names.Value.Marker;
        }

        if (!PolicyHash.SameMultiset(inline, role.InlinePolicyHashes))
        {
            return "inline policy hashes differ from the manifest";
        }

        var attached = new List<string?>();
        marker = null;
        for (var page = 0; ; page++)
        {
            if (page == Paging.MaxPages)
            {
                return "ListAttachedRolePolicies did not finish paginating";
            }

            var list = await control.CallAsync(false, t => client.ListAttachedRolePoliciesAsync(new ListAttachedRolePoliciesRequest { RoleName = roleName, Marker = marker }, t), ct);
            if (!list.Succeeded)
            {
                return $"ListAttachedRolePolicies did not succeed ({list.Response.Kind})";
            }

            foreach (var policy in list.Value!.AttachedPolicies ?? [])
            {
                if (policy.PolicyName == StopPolicyName)
                {
                    return "drtest-stop is attached: the run must not start";
                }

                var meta = await control.CallAsync(false, t => client.GetPolicyAsync(new GetPolicyRequest { PolicyArn = policy.PolicyArn }, t), ct);
                if (!meta.Succeeded || meta.Value!.Policy?.DefaultVersionId is not { } versionId)
                {
                    return $"GetPolicy did not succeed ({meta.Response.Kind})";
                }

                var version = await control.CallAsync(false, t => client.GetPolicyVersionAsync(new GetPolicyVersionRequest { PolicyArn = policy.PolicyArn, VersionId = versionId }, t), ct);
                if (!version.Succeeded)
                {
                    return $"GetPolicyVersion did not succeed ({version.Response.Kind})";
                }

                attached.Add(PolicyHash.Of(version.Value!.PolicyVersion?.Document, urlEncoded: true));
            }

            if (list.Value.IsTruncated != true)
            {
                break;
            }

            marker = list.Value.Marker;
        }

        return PolicyHash.SameMultiset(attached, role.AttachedPolicyHashes) ? null : "attached policy hashes differ from the manifest";
    }
}

/// <summary>X-05 tag inventory (observer): every resource tagged with this run id is a manifest resource, and every
/// manifest bucket and key is present (IAM roles are checked by X-06; if the tagging API returns them they must be
/// manifest roles).</summary>
public sealed class TagInventoryInspector(CredentialSupplier observer, ControlPlane control, AwsTransport transport) : IInventoryInspector
{
    public async Task<InspectionResult> VerifyTaggedInventoryAsync(ResourceManifest manifest, CancellationToken ct)
    {
        var credentials = await observer(ct);
        if (credentials is null)
        {
            return InspectionResult.Blocked("observer session unavailable");
        }

        using var client = new AmazonResourceGroupsTaggingAPIClient(ExplicitCredentials.Require(credentials), transport.Configure(new AmazonResourceGroupsTaggingAPIConfig()));
        var found = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;
        for (var page = 0; ; page++)
        {
            if (page == Paging.MaxPages)
            {
                return InspectionResult.Fail("GetResources did not finish paginating");
            }

            var request = new GetResourcesRequest
            {
                TagFilters = [new TagFilter { Key = HarnessConstants.RunIdTagKey, Values = [manifest.RunId] }],
                PaginationToken = token,
            };
            var listed = await control.CallAsync(false, t => client.GetResourcesAsync(request, t), ct);
            if (!listed.Succeeded)
            {
                return InspectionResult.Fail($"GetResources did not succeed ({listed.Response.Kind} {listed.Response.ErrorCode})");
            }

            foreach (var mapping in listed.Value!.ResourceTagMappingList ?? [])
            {
                found.Add(mapping.ResourceARN);
            }

            token = listed.Value.PaginationToken;
            if (string.IsNullOrEmpty(token))
            {
                break;
            }
        }

        var required = manifest.Buckets.Select(b => $"arn:aws:s3:::{b.Name}").Concat(manifest.Keys.Select(k => k.Arn)).ToHashSet(StringComparer.Ordinal);
        var allowed = required.Concat(manifest.Roles.Select(r => r.Arn)).ToHashSet(StringComparer.Ordinal);
        var missing = required.Count(arn => !found.Contains(arn));
        var unexpected = found.Count(arn => !allowed.Contains(arn));
        return missing == 0 && unexpected == 0
            ? InspectionResult.Pass("tag inventory equals the manifest")
            : InspectionResult.Fail($"tag inventory differs from the manifest ({missing} missing, {unexpected} unexpected)");
    }
}

/// <summary>X-07 live part (observer): the account analyzer <c>drtest-external-access</c> is ACTIVE, every run
/// resource (buckets, keys, roles) has an analyzed result at or after the last setup change, and there are zero
/// active findings for run resources. Pending results are never proof.</summary>
public sealed class AccessAnalyzerInspector(CredentialSupplier observer, ControlPlane control, AwsTransport transport) : IGovernanceInspector
{
    public const string AnalyzerName = "drtest-external-access";

    public async Task<InspectionResult> VerifyAnalyzerAsync(ResourceManifest manifest, CancellationToken ct)
    {
        var credentials = await observer(ct);
        if (credentials is null)
        {
            return InspectionResult.Blocked("observer session unavailable");
        }

        using var client = new AmazonAccessAnalyzerClient(ExplicitCredentials.Require(credentials), transport.Configure(new AmazonAccessAnalyzerConfig()));
        var analyzer = await control.CallAsync(false, t => client.GetAnalyzerAsync(new GetAnalyzerRequest { AnalyzerName = AnalyzerName }, t), ct);
        if (!analyzer.Succeeded || analyzer.Value!.Analyzer is not { } a)
        {
            return InspectionResult.Fail($"GetAnalyzer did not succeed ({analyzer.Response.Kind} {analyzer.Response.ErrorCode})");
        }

        var expectedArn = $"arn:aws:access-analyzer:{HarnessConstants.Region}:{manifest.AccountId}:analyzer/{AnalyzerName}";
        if (a.Arn != expectedArn || a.Status != AnalyzerStatus.ACTIVE || a.Type != Amazon.AccessAnalyzer.Type.ACCOUNT)
        {
            return InspectionResult.Fail("the analyzer is not the ACTIVE account analyzer of this account and Region");
        }

        var resources = manifest.Buckets.Select(b => $"arn:aws:s3:::{b.Name}").Concat(manifest.Keys.Select(k => k.Arn)).Concat(manifest.Roles.Select(r => r.Arn)).ToList();
        foreach (var resource in resources)
        {
            var analyzed = await control.CallAsync(false, t => client.GetAnalyzedResourceAsync(new GetAnalyzedResourceRequest { AnalyzerArn = expectedArn, ResourceArn = resource }, t), ct);
            if (!analyzed.Succeeded || analyzed.Value!.Resource?.AnalyzedAt is not { } at)
            {
                return InspectionResult.Fail($"a run resource has no analyzed result ({analyzed.Response.Kind} {analyzed.Response.ErrorCode})");
            }

            if (new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) < manifest.LastSetupChange)
            {
                return InspectionResult.Fail("a run resource was analyzed before the last setup change (stale)");
            }
        }

        var runResources = resources.ToHashSet(StringComparer.Ordinal);
        string? token = null;
        var activeForRun = 0;
        for (var page = 0; ; page++)
        {
            if (page == Paging.MaxPages)
            {
                return InspectionResult.Fail("ListFindings did not finish paginating");
            }

            var request = new ListFindingsRequest
            {
                AnalyzerArn = expectedArn,
                Filter = new Dictionary<string, Criterion> { ["status"] = new() { Eq = ["ACTIVE"] } },
                NextToken = token,
            };
            var findings = await control.CallAsync(false, t => client.ListFindingsAsync(request, t), ct);
            if (!findings.Succeeded)
            {
                return InspectionResult.Fail($"ListFindings did not succeed ({findings.Response.Kind} {findings.Response.ErrorCode})");
            }

            activeForRun += (findings.Value!.Findings ?? []).Count(f => f.Resource is not null && runResources.Contains(f.Resource));
            token = findings.Value.NextToken;
            if (string.IsNullOrEmpty(token))
            {
                break;
            }
        }

        return activeForRun == 0
            ? InspectionResult.Pass("analyzer ACTIVE, all run resources freshly analyzed, zero active findings")
            : InspectionResult.Fail($"{activeForRun} active finding(s) for run resources");
    }
}

/// <summary>RV-01 (observer): the account-level S3 Block Public Access configuration.</summary>
public interface IAccountPrivacyReader
{
    /// <summary>Null facts if unavailable; otherwise whether all four settings are on.</summary>
    Task<(ProviderResponse Response, bool? AllFourEnabled)> ReadAccountPublicAccessBlockAsync(CancellationToken ct);
}

public sealed class S3ControlAccountPrivacyReader(CredentialSupplier observer, string accountId, ControlPlane control, AwsTransport transport) : IAccountPrivacyReader
{
    public async Task<(ProviderResponse Response, bool? AllFourEnabled)> ReadAccountPublicAccessBlockAsync(CancellationToken ct)
    {
        var credentials = await observer(ct);
        if (credentials is null)
        {
            return (ProviderResponse.NotAttempted, null);
        }

        using var client = new AmazonS3ControlClient(ExplicitCredentials.Require(credentials), transport.Configure(new AmazonS3ControlConfig()));
        var result = await control.CallAsync(false, t => client.GetPublicAccessBlockAsync(new Amazon.S3Control.Model.GetPublicAccessBlockRequest { AccountId = accountId }, t), ct);
        if (!result.Succeeded)
        {
            // NoSuchPublicAccessBlockConfiguration means no account-level BPA at all: a fact, not an error.
            return result.Response.ErrorCode == ErrorCodes.NoSuchPublicAccessBlockConfiguration ? (result.Response with { Kind = ResponseKind.Success }, false) : (result.Response, null);
        }

        var c = result.Value!.PublicAccessBlockConfiguration;
        return (ProviderResponse.Ok(), c is not null && c.BlockPublicAcls == true && c.IgnorePublicAcls == true && c.BlockPublicPolicy == true && c.RestrictPublicBuckets == true);
    }
}
