using DocRelay.Spikes.StorageRemote.Configuration;

namespace DocRelay.Spikes.StorageRemote.Manifest;

/// <summary>
/// The approved resource manifest for one Phase 1 run (runbook §6.1.2). It is written by setup, reviewed by the
/// operator, and stays on the operator's workstation: it contains the account id and ARNs. Only its SHA-256 and
/// sanitized gate statuses enter evidence. The manifest hash is NOT proof of owner authorization; the
/// authorization reference points to the owner's written decision.
/// </summary>
public sealed record ResourceManifest(
    int SchemaVersion,
    string RunId,
    string AccountId,
    string Region,
    string Phase,
    string AuthorizationReference,
    IReadOnlyList<string> AuthorizedCaseIds,
    ManifestWindow Window,
    DateTimeOffset LastSetupChange,
    GovernanceRecord Governance,
    IReadOnlyList<ManifestBucket> Buckets,
    IReadOnlyList<ManifestKey> Keys,
    IReadOnlyList<ManifestRole> Roles,
    RunLimits Limits);

public sealed record ManifestWindow(DateTimeOffset NotBefore, DateTimeOffset NotAfter);

/// <summary>Access Analyzer gate G-09 as recorded after setup (runbook §3.4).</summary>
public sealed record GovernanceRecord(
    string AnalyzerStatus,
    int ActiveExternalFindings,
    bool AllRunResourcesAnalyzed,
    DateTimeOffset AnalyzedAt);

public sealed record ManifestBucket(
    string LogicalName,
    string Name,
    string KmsKeyLogicalName,
    IReadOnlyDictionary<string, string> Tags,
    BucketConfigurationHashes ConfigurationHashes);

/// <summary>SHA-256 of the canonical JSON (<see cref="CanonicalJson"/>) of each reviewed configuration document.
/// <c>Cors</c> is null for buckets that must have no CORS configuration.</summary>
public sealed record BucketConfigurationHashes(
    string Policy,
    string? Cors,
    string Lifecycle,
    string Encryption,
    string PublicAccessBlock,
    string OwnershipControls);

public sealed record ManifestKey(
    string LogicalName,
    string Arn,
    IReadOnlyDictionary<string, string> Tags,
    string KeyPolicyHash);

public sealed record ManifestRole(
    string Alias,
    string Arn,
    string PermissionsBoundaryName,
    string TrustPolicyHash,
    IReadOnlyList<string> AttachedPolicyHashes,
    IReadOnlyList<string> InlinePolicyHashes);
