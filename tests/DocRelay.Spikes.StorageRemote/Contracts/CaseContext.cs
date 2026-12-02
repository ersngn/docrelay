using System.Security.Cryptography;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Results;

namespace DocRelay.Spikes.StorageRemote.Contracts;

/// <summary>What a contract case may use: role-scoped (budgeted) ports, the manifest's resources, a clock and a
/// delay. A case never receives administrator, setup or cleanup credentials and cannot change policies.</summary>
public sealed class CaseContext(
    string runId,
    ResourceManifest manifest,
    IReadOnlyDictionary<RoleAlias, IS3Port> ports,
    IClock clock,
    Func<TimeSpan, CancellationToken, Task> delay,
    Func<RoleAlias, string, CancellationToken, Task<IS3Port?>>? narrowedSession = null,
    IAccountPrivacyReader? accountPrivacy = null,
    IKeyFactsReader? keyFacts = null,
    Execution.OperatorEvidenceDocument? operatorEvidence = null,
    IBrowserRunner? browser = null)
{
    /// <summary>The gate-validated, human-reviewed operator evidence (null when none is in scope).</summary>
    public Execution.OperatorEvidenceDocument? OperatorEvidence => operatorEvidence;

    /// <summary>The browser bridge, or null when unavailable (browser cases then become BLOCKED).</summary>
    public IBrowserRunner? Browser => browser;

    /// <summary>A session of <paramref name="role"/> narrowed by an inline session policy (never a policy change).
    /// Throws <see cref="RoleUnavailableException"/> when unavailable, which the coordinator records as BLOCKED.</summary>
    public async Task<IS3Port> NarrowedAsync(RoleAlias role, string sessionPolicyJson, CancellationToken ct) =>
        narrowedSession is not null && await narrowedSession(role, sessionPolicyJson, ct) is { } port ? port : throw new RoleUnavailableException(role);

    /// <summary>The observer's account-level Block Public Access reader (S3 Control), or null if unavailable.</summary>
    public IAccountPrivacyReader? AccountPrivacy => accountPrivacy;

    /// <summary>The observer's KMS key-facts reader, or null if unavailable.</summary>
    public IKeyFactsReader? KeyFacts => keyFacts;

    public string RunId => runId;

    public IClock Clock => clock;

    public Func<TimeSpan, CancellationToken, Task> Delay => delay;

    /// <summary>The role's port. A case asking for an identity that has no session gets a clear exception (the
    /// coordinator turns it into BLOCKED); there is never a fallback to another identity.</summary>
    public IS3Port As(RoleAlias role) =>
        ports.TryGetValue(role, out var port) ? port : throw new RoleUnavailableException(role);

    public string Bucket(string logicalName) => manifest.Buckets.Single(b => b.LogicalName == logicalName).Name;

    public string KeyArn(string logicalName) => manifest.Keys.Single(k => k.LogicalName == logicalName).Arn;

    public ResourceManifest Manifest => manifest;

    /// <summary>A fresh object key in the upload signer's prefix (<c>ws/*</c>), unique per case and attempt.</summary>
    public string NewKey(string caseId) => $"ws/{runId}/{caseId.ToLowerInvariant()}/{Guid.NewGuid():N}";

    public async Task<int?> CountVersionsAsync(string bucketLogicalName, string key, CancellationToken ct)
    {
        var result = await As(RoleAlias.Obs).CountVersionsAsync(Bucket(bucketLogicalName), key, ct);
        return result.Response.Kind == ResponseKind.Success ? result.Count : null;
    }

    /// <summary>Positive write by <paramref name="writer"/>; passes only with a concrete version id.</summary>
    public async Task<(CaseOutcome Outcome, string? VersionId)> SeedAsync(RoleAlias writer, string bucketLogicalName, string key, byte[] body, CancellationToken ct)
    {
        var put = await As(writer).PutAsync(new PutRequest(Bucket(bucketLogicalName), key, body, Payloads.Sha256Base64(body)), ct);
        var outcome = CaseEvaluator.EvaluatePositive(put.Response, Payloads.IsConcreteVersion(put.VersionId));
        return (outcome, outcome.Status == CaseStatus.Passed ? put.VersionId : null);
    }
}

public sealed class RoleUnavailableException(RoleAlias role)
    : InvalidOperationException($"no session for role {RoleAliases.Name(role)}")
{
    public RoleAlias Role { get; } = role;
}

/// <summary>Deterministic synthetic payloads (no customer data).</summary>
public static class Payloads
{
    public static byte[] Synthetic(long length, int seed)
    {
        if (length is < 0 or > HarnessConstants.BoundaryOversizeBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "synthetic payloads never exceed the single RV-04 boundary length");
        }

        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    public static string Sha256Base64(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(SHA256.HashData(bytes));

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>S3 uses the literal "null" for unversioned writes: never a pin (same rule as the D01 spike).</summary>
    public static bool IsConcreteVersion(string? versionId) =>
        !string.IsNullOrWhiteSpace(versionId) && !string.Equals(versionId, "null", StringComparison.Ordinal);
}
