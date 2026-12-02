using DocRelay.Spikes.StorageRemote.Manifest;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>
/// Fail-closed placeholders for capabilities whose AWS SDK packages are NOT approved (dependency approval
/// request: docs/evidence/D01-REMOTE-TEST-HARNESS.md §6). They never succeed, never fake a provider response and
/// never touch the network. A run reaching them stops with BLOCKED.
/// </summary>
public static class DependencyBlocks
{
    public const string Sts = "BLOCKED_DEPENDENCY_APPROVAL: AWSSDK.SecurityToken (STS GetCallerIdentity, AssumeRole) is not approved";
    public const string Sso = "BLOCKED_DEPENDENCY_APPROVAL: AWSSDK.SSO and AWSSDK.SSOOIDC (Identity Center credential resolution) are not approved";
    public const string Kms = "BLOCKED_DEPENDENCY_APPROVAL: AWSSDK.KeyManagementService (DescribeKey, GetKeyPolicy, GetKeyRotationStatus, ListResourceTags) is not approved";
    public const string Iam = "BLOCKED_DEPENDENCY_APPROVAL: AWSSDK.IdentityManagement (role, trust, boundary and policy inspection) is not approved";
    public const string Tagging = "BLOCKED_DEPENDENCY_APPROVAL: AWSSDK.ResourceGroupsTaggingAPI (tag inventory) is not approved";
    public const string AccessAnalyzer = "BLOCKED_DEPENDENCY_APPROVAL: AWSSDK.AccessAnalyzer (analyzer status and findings) is not approved";
}

public sealed class BlockedIdentityVerifier : IIdentityVerifier
{
    public Task<IdentityResult> GetCallerIdentityAsync(CancellationToken ct) =>
        Task.FromResult(new IdentityResult(true, $"{DependencyBlocks.Sts}; {DependencyBlocks.Sso}", null));
}

public sealed class BlockedRoleCredentialSource : IRoleCredentialSource
{
    public Task<RoleSessionResult> AssumeAsync(RoleAlias role, string? sessionPolicyJson, TimeSpan duration, CancellationToken ct) =>
        Task.FromResult(new RoleSessionResult(true, $"{DependencyBlocks.Sts}; {DependencyBlocks.Sso}", null));
}

public sealed class BlockedKeyInspector : IKeyInspector
{
    public Task<InspectionResult> VerifyKeysAsync(ResourceManifest manifest, CancellationToken ct) =>
        Task.FromResult(InspectionResult.Blocked(DependencyBlocks.Kms));
}

public sealed class BlockedRoleInspector : IRoleInspector
{
    public Task<InspectionResult> VerifyRolesAsync(ResourceManifest manifest, CancellationToken ct) =>
        Task.FromResult(InspectionResult.Blocked(DependencyBlocks.Iam));
}

public sealed class BlockedInventoryInspector : IInventoryInspector
{
    public Task<InspectionResult> VerifyTaggedInventoryAsync(ResourceManifest manifest, CancellationToken ct) =>
        Task.FromResult(InspectionResult.Blocked(DependencyBlocks.Tagging));
}

public sealed class BlockedGovernanceInspector : IGovernanceInspector
{
    public Task<InspectionResult> VerifyAnalyzerAsync(ResourceManifest manifest, CancellationToken ct) =>
        Task.FromResult(InspectionResult.Blocked(DependencyBlocks.AccessAnalyzer));
}
