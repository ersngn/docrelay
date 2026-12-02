using DocRelay.Spikes.StorageRemote.Manifest;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>
/// Fail-closed placeholders used whenever a real adapter cannot be built: for example, the operator's Identity
/// Center profile is missing or non-conforming, or its credentials cannot be resolved. They never succeed, never
/// fake a provider response and never touch the network. A run reaching them stops with BLOCKED.
/// </summary>
public static class DependencyBlocks
{
    public const string OperatorSession = "BLOCKED: no conforming operator Identity Center session is available";
    public const string Sts = OperatorSession;
}

public sealed class BlockedIdentityVerifier(string reason = DependencyBlocks.OperatorSession) : IIdentityVerifier
{
    public Task<IdentityResult> GetCallerIdentityAsync(CancellationToken ct) => Task.FromResult(new IdentityResult(true, reason, null));
}

public sealed class BlockedRoleCredentialSource(string reason = DependencyBlocks.OperatorSession) : IRoleCredentialSource
{
    public Task<RoleSessionResult> AssumeAsync(RoleAlias role, string? sessionPolicyJson, TimeSpan duration, CancellationToken ct) =>
        Task.FromResult(new RoleSessionResult(true, reason, null));
}

public sealed class BlockedKeyInspector(string reason = DependencyBlocks.OperatorSession) : IKeyInspector
{
    public Task<InspectionResult> VerifyKeysAsync(ResourceManifest manifest, CancellationToken ct) => Task.FromResult(InspectionResult.Blocked(reason));
}

public sealed class BlockedRoleInspector(string reason = DependencyBlocks.OperatorSession) : IRoleInspector
{
    public Task<InspectionResult> VerifyRolesAsync(ResourceManifest manifest, CancellationToken ct) => Task.FromResult(InspectionResult.Blocked(reason));
}

public sealed class BlockedInventoryInspector(string reason = DependencyBlocks.OperatorSession) : IInventoryInspector
{
    public Task<InspectionResult> VerifyTaggedInventoryAsync(ResourceManifest manifest, CancellationToken ct) => Task.FromResult(InspectionResult.Blocked(reason));
}

public sealed class BlockedGovernanceInspector(string reason = DependencyBlocks.OperatorSession) : IGovernanceInspector
{
    public Task<InspectionResult> VerifyAnalyzerAsync(ResourceManifest manifest, CancellationToken ct) => Task.FromResult(InspectionResult.Blocked(reason));
}
