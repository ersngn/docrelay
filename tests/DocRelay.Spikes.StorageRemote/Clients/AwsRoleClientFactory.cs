using Amazon.Runtime;
using DocRelay.Spikes.StorageRemote.Execution;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>
/// Creates one role-scoped S3 port per Phase 1 identity. It refuses to do anything unless the offline gate is
/// <see cref="GateState.Open"/>, obtains a fresh short-lived session per role from the operator-side
/// <see cref="IRoleCredentialSource"/> (never shares credentials between identities, never falls back to another
/// identity, never uses setup or cleanup administrators), and never creates roles or attaches policies.
/// Every S3 client uses the given <see cref="AwsTransport"/> (production by default; synthetic in offline tests).
/// </summary>
public sealed class AwsRoleClientFactory(GateDecision gate, IRoleCredentialSource credentials, AwsTransport? transport = null)
{
    public static readonly TimeSpan SessionDuration = TimeSpan.FromHours(1);

    /// <summary>S3 adapters constructed in this process with ANY transport (synthetic ones included). Use
    /// <see cref="AwsTransport.ProductionClients"/> to assert that no real network client exists.</summary>
    public static int ConstructedClients => AwsSdkS3Port.ConstructedClients;

    public Task<(IS3Port? Port, string Reason)> CreateAsync(RoleAlias role, string? sessionPolicyJson, CancellationToken ct) =>
        CreateAsync(role, sessionPolicyJson, SessionDuration, ct);

    public async Task<(IS3Port? Port, string Reason)> CreateAsync(RoleAlias role, string? sessionPolicyJson, TimeSpan duration, CancellationToken ct)
    {
        if (gate.State != GateState.Open || !gate.IssuedByGate || gate.Manifest is null)
        {
            throw new InvalidOperationException("AWS clients may only be created after the remote execution gate is open");
        }

        var session = await credentials.AssumeAsync(role, sessionPolicyJson, duration, ct);
        if (session.IsBlocked || session.Credentials is not AWSCredentials awsCredentials)
        {
            return (null, session.Reason);
        }

        return (new AwsSdkS3Port(role, awsCredentials, gate.Manifest.AccountId, gate.Manifest.Buckets.Select(b => b.Name), transport), "role session created");
    }
}
