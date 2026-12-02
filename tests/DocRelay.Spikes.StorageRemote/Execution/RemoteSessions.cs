using System.Collections.Concurrent;
using Amazon.Runtime;
using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.Execution;

/// <summary>
/// Where the real adapters get their network transport and the operator's credentials. <see cref="Production"/>
/// is the only environment the remote entry point uses; its operator credentials are UNCONDITIONALLY BLOCKED
/// (<see cref="BlockedOperatorCredentials"/>). Offline tests use a synthetic transport and synthetic credentials, so
/// they never read the workstation's AWS profiles or caches and never reach the network.
/// </summary>
public sealed record AdapterEnvironment(
    AwsTransport Transport,
    Func<RemoteRunConfiguration, ResourceManifest, OperatorCredentialResult> OperatorCredentials,
    bool OperatorCredentialsControlled)
{
    /// <summary>
    /// Why the production operator-credential path is BLOCKED (section 6 safety check, 2026-12-02): the SDK's
    /// Identity Center credentials (<c>SSOAWSCredentials</c>, a <c>RefreshingAWSCredentials</c>) create their own
    /// SSO and SSOOIDC service clients internally (<c>SSOServiceClientHelpers.CreateClient</c>; only a proxy is
    /// configurable), both for the first retrieval and for every refresh, and the methods that accept a client
    /// are private. Those requests do not use <see cref="AwsTransport"/> (no-proxy handler, no retries, timeout),
    /// cannot be reserved in the budget or journal, and a refresh can occur inside any later STS call. Overriding the
    /// refresh would be a custom credential provider, which is not allowed.
    /// </summary>
    public const string UncontrolledCredentialRetrieval =
        "BLOCKED: the SDK's internal Identity Center credential retrieval and refresh (SSO GetRoleCredentials, SSOOIDC token refresh) run outside the harness transport, deadline and accounting controls; remote execution stays blocked pending an operator-safe solution";

    /// <summary>Why the production delegate itself yields nothing (credential containment, evidence §16).</summary>
    public const string ProductionCredentialResolutionBlocked =
        "BLOCKED: production operator credential resolution is disabled in this harness (no profile store, resolver or SDK credential provider is reachable from the remote entry point); a separately authorized credential architecture is required";

    public static AdapterEnvironment Production { get; } = new(
        AwsTransport.Production,
        BlockedOperatorCredentials,
        OperatorCredentialsControlled: false);

    /// <summary>
    /// The ONLY production operator-credential source, unconditionally blocked: it reads no profile, builds no
    /// resolver and creates no SDK credentials. The <see cref="OperatorCredentialsControlled"/> guard stays, but
    /// removing or breaking it still yields no credentials (CredentialContainmentTests). Two independent controls,
    /// not one.
    /// </summary>
    private static OperatorCredentialResult BlockedOperatorCredentials(RemoteRunConfiguration _, ResourceManifest __) =>
        new(null, ProductionCredentialResolutionBlocked);
}

/// <summary>
/// Short-lived role sessions for the run. Sessions last 1 hour; before each case, a session older than
/// <see cref="RefreshAfter"/> is replaced (a new AssumeRole through the same budgeted, stoppable control plane),
/// so a case never starts with less than about 20 minutes of session left. A role whose session cannot be
/// (re)created is removed: its cases become BLOCKED; there is never a fallback to another identity. This is not a
/// custom credential provider: every session is a plain SDK <see cref="SessionAWSCredentials"/> from STS.
/// </summary>
public sealed class RoleSessionPool(AwsRoleClientFactory factory, RequestBudget budget, StopController stop, IClock clock) : IDisposable
{
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(40);

    private readonly ConcurrentDictionary<RoleAlias, IS3Port> _ports = new();
    private readonly ConcurrentDictionary<RoleAlias, DateTimeOffset> _created = new();
    private readonly List<IDisposable> _retired = [];

    /// <summary>The live role → port view handed to <see cref="Contracts.CaseContext"/>.</summary>
    public IReadOnlyDictionary<RoleAlias, IS3Port> Ports => _ports;

    public async Task<(IS3Port? Port, string Reason)> GetAsync(RoleAlias role, CancellationToken ct)
    {
        if (_ports.TryGetValue(role, out var current) && _created.TryGetValue(role, out var at) && clock.UtcNow - at < RefreshAfter)
        {
            return (current, "session current");
        }

        var (raw, reason) = await factory.CreateAsync(role, null, ct);
        if (raw is null)
        {
            if (_ports.TryRemove(role, out var stale))
            {
                Retire(stale);
            }

            return (null, reason);
        }

        var port = new BudgetedS3Port(raw, budget, stop);
        if (_ports.TryGetValue(role, out var previous))
        {
            Retire(previous);
        }

        _ports[role] = port;
        _created[role] = clock.UtcNow;
        return (port, reason);
    }

    /// <summary>Called by the coordinator before each case for the case's identities.</summary>
    public async Task PrepareAsync(IReadOnlyList<RoleAlias> roles, CancellationToken ct)
    {
        foreach (var role in roles.Distinct())
        {
            await GetAsync(role, ct);
        }
    }

    /// <summary>A separate session narrowed by an inline session policy (RV-08, RV-26, RV-27.1). Session
    /// policies can only narrow the role; the harness never changes any IAM, bucket or key policy.</summary>
    public async Task<IS3Port?> NarrowedAsync(RoleAlias role, string sessionPolicyJson, CancellationToken ct)
    {
        var (raw, _) = await factory.CreateAsync(role, sessionPolicyJson, ct);
        if (raw is null)
        {
            return null;
        }

        lock (_retired)
        {
            if (raw is IDisposable disposable)
            {
                _retired.Add(disposable);
            }
        }

        return new BudgetedS3Port(raw, budget, stop);
    }

    public void Dispose()
    {
        foreach (var port in _ports.Values)
        {
            Retire(port);
        }

        lock (_retired)
        {
            foreach (var d in _retired)
            {
                d.Dispose();
            }

            _retired.Clear();
        }
    }

    private void Retire(IS3Port port)
    {
        if (port is BudgetedS3Port { Inner: IDisposable inner })
        {
            lock (_retired)
            {
                _retired.Add(inner);
            }
        }
    }
}

/// <summary>A cached role session for an inspector (the observer): re-assumed when less than 20 minutes remain.
/// Unavailable sessions return null, so the inspector reports BLOCKED without any request.</summary>
public sealed class CachedRoleCredentials(IRoleCredentialSource source, RoleAlias role, IClock clock)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (AWSCredentials Credentials, DateTimeOffset Expires)? _current;

    public async Task<AWSCredentials?> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_current is { } c && c.Expires - clock.UtcNow > TimeSpan.FromMinutes(20))
            {
                return c.Credentials;
            }

            var session = await source.AssumeAsync(role, null, AwsRoleClientFactory.SessionDuration, ct);
            if (session.IsBlocked || session.Credentials is not AWSCredentials credentials || session.Expires is not { } expires)
            {
                _current = null;
                return null;
            }

            _current = (credentials, expires);
            return credentials;
        }
        finally
        {
            _gate.Release();
        }
    }
}
