using Amazon.Runtime;
using DocRelay.Spikes.StorageRemote.Execution;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>
/// Creates one role-scoped S3 port per Phase 1 identity. It refuses to do anything unless the offline gate is
/// <see cref="GateState.Open"/>, obtains a fresh short-lived session per role from the operator-side
/// <see cref="IRoleCredentialSource"/> (never shares credentials between identities, never falls back to another
/// identity, never uses setup or cleanup administrators), and never creates roles or attaches policies.
/// With the current dependency approvals the credential source is <see cref="BlockedRoleCredentialSource"/>, so
/// no AWS client is ever constructed.
/// </summary>
public sealed class AwsRoleClientFactory(GateDecision gate, IRoleCredentialSource credentials)
{
    public static readonly TimeSpan SessionDuration = TimeSpan.FromHours(1);

    /// <summary>Number of AWS SDK S3 clients constructed in this process (counted in the adapter's constructor).</summary>
    public static int ConstructedClients => AwsSdkS3Port.ConstructedClients;

    public async Task<(IS3Port? Port, string Reason)> CreateAsync(RoleAlias role, string? sessionPolicyJson, CancellationToken ct)
    {
        if (gate.State != GateState.Open || !gate.IssuedByGate || gate.Manifest is null)
        {
            throw new InvalidOperationException("AWS clients may only be created after the remote execution gate is open");
        }

        var session = await credentials.AssumeAsync(role, sessionPolicyJson, SessionDuration, ct);
        if (session.IsBlocked || session.Credentials is not AWSCredentials awsCredentials)
        {
            return (null, session.Reason);
        }

        return (new AwsSdkS3Port(role, awsCredentials, gate.Manifest.AccountId, gate.Manifest.Buckets.Select(b => b.Name)), "role session created");
    }
}
