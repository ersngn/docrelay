using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.Execution;

public enum GateResult
{
    Passed,
    Failed,
    Blocked,
    NotReached,
}

public sealed record PreflightGate(string Id, GateResult Result, string Reason);

public sealed record PreflightReport(IReadOnlyList<PreflightGate> Gates)
{
    public bool AllPassed => Gates.Count == ExecutionPreflight.GateIds.Count && Gates.All(g => g.Result == GateResult.Passed);
}

/// <summary>Everything the network stages of the execution preflight need. Every member is an adapter; the
/// blocked ones fail closed.</summary>
public sealed record PreflightPorts(
    IIdentityVerifier Identity,
    Func<RoleAlias, CancellationToken, Task<(IS3Port? Port, string Reason)>> RoleSession,
    IKeyInspector Keys,
    IRoleInspector Roles,
    IInventoryInspector Inventory,
    IGovernanceInspector Governance,
    Func<CancellationToken, Task<(IProbeTransport? Transport, string Reason)>> ProbeUploader,
    Func<IProbeTransport, StopProbe> ProbeFactory);

/// <summary>
/// Execution preflight X-00..X-08 (runbook §6.1.2, H-03, H-13). Strict order: offline (X-00, already done by the
/// gate) → identity (X-01, normally the first AWS API call; credential resolution may contact sign-in endpoints
/// before it) → Region by construction (X-02) → read-only resource checks (X-03..X-07) → the first write, the
/// stop-probe positive control (X-08). The first failed or blocked gate aborts; later gates are NOT_REACHED, and
/// no storage write happens before X-00..X-07 pass. Mandatory checks cannot be skipped.
/// </summary>
public sealed class ExecutionPreflight(GateDecision gate, PreflightPorts ports, Action<string>? trace = null)
{
    public static readonly IReadOnlyList<string> GateIds = ["X-00", "X-01", "X-02", "X-03", "X-04", "X-05", "X-06", "X-07", "X-08"];

    private const string TestRunnerRolePrefix = "assumed-role/AWSReservedSSO_" + HarnessConstants.TestRunnerPermissionSet + "_";

    public StopProbe? Probe { get; private set; }

    public async Task<PreflightReport> RunAsync(CancellationToken ct)
    {
        var gates = new List<PreflightGate>();
        try
        {
            return await RunCoreAsync(gates, ct);
        }
#pragma warning disable CA1031 // Any adapter exception fails the current gate with a sanitized reason, never escapes.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var failing = GateIds[Math.Min(gates.Count, GateIds.Count - 1)];
            gates.Add(new(failing, GateResult.Failed, $"{ex.GetType().Name} during {failing} (details withheld)"));
            return Finish(gates);
        }
    }

    private async Task<PreflightReport> RunCoreAsync(List<PreflightGate> gates, CancellationToken ct)
    {
        if (gate.State != GateState.Open || !gate.IssuedByGate || gate.Manifest is null || gate.Configuration is null)
        {
            gates.Add(new("X-00", GateResult.Failed, "offline gate is not open"));
            return Finish(gates);
        }

        var manifest = gate.Manifest;
        gates.Add(new("X-00", GateResult.Passed, "offline configuration and manifest valid"));

        trace?.Invoke("X-01");
        var identity = await ports.Identity.GetCallerIdentityAsync(ct);
        if (!Add(gates, "X-01", identity.IsBlocked, IdentityMatches(identity.Identity, manifest.AccountId), identity.IsBlocked ? identity.Reason : "caller identity"))
        {
            return Finish(gates);
        }

        // X-02: every AWS client is created with RegionEndpoint.EUCentral1 in code (AwsSdkS3Port.HardenedConfig).
        gates.Add(new("X-02", GateResult.Passed, "Region pinned to eu-central-1 by construction"));

        trace?.Invoke("X-03");
        var (observer, observerReason) = await ports.RoleSession(RoleAlias.Obs, ct);
        if (observer is null)
        {
            gates.Add(new("X-03", GateResult.Blocked, observerReason));
            return Finish(gates);
        }

        var buckets = await StorageInspector.VerifyBucketsAsync(observer, manifest, ct);
        if (!Add(gates, "X-03", buckets.IsBlocked, buckets.Passed, buckets.Reason))
        {
            return Finish(gates);
        }

        trace?.Invoke("X-04");
        var keys = await ports.Keys.VerifyKeysAsync(manifest, ct);
        if (!Add(gates, "X-04", keys.IsBlocked, keys.Passed, keys.Reason))
        {
            return Finish(gates);
        }

        trace?.Invoke("X-05");
        var inventory = await ports.Inventory.VerifyTaggedInventoryAsync(manifest, ct);
        var listed = inventory.Passed ? await StorageInspector.VerifyBucketListingAsync(observer, manifest, ct) : inventory;
        if (!Add(gates, "X-05", listed.IsBlocked, listed.Passed, listed.Reason))
        {
            return Finish(gates);
        }

        trace?.Invoke("X-06");
        var roles = await ports.Roles.VerifyRolesAsync(manifest, ct);
        if (!Add(gates, "X-06", roles.IsBlocked, roles.Passed, roles.Reason))
        {
            return Finish(gates);
        }

        trace?.Invoke("X-07");
        var governance = await ports.Governance.VerifyAnalyzerAsync(manifest, ct);
        if (!Add(gates, "X-07", governance.IsBlocked, governance.Passed, governance.Reason))
        {
            return Finish(gates);
        }

        trace?.Invoke("X-08");
        var (uploader, uploaderReason) = await ports.ProbeUploader(ct);
        if (uploader is null)
        {
            gates.Add(new("X-08", GateResult.Blocked, uploaderReason));
            return Finish(gates);
        }

        Probe = ports.ProbeFactory(uploader);
        var control = await Probe.RunPositiveControlAsync(ct);
        Add(gates, "X-08", control.Status == CaseStatus.Blocked, control.Status == CaseStatus.Passed, control.Reason);
        return Finish(gates);
    }

    private static bool IdentityMatches(CallerIdentity? identity, string expectedAccount) =>
        identity is not null
        && identity.Account == expectedAccount
        && identity.Arn.StartsWith($"arn:aws:sts::{expectedAccount}:{TestRunnerRolePrefix}", StringComparison.Ordinal)
        && identity.Arn.IndexOf('/', $"arn:aws:sts::{expectedAccount}:{TestRunnerRolePrefix}".Length) > 0;

    private static bool Add(List<PreflightGate> gates, string id, bool blocked, bool passed, string reason)
    {
        var result = blocked ? GateResult.Blocked : passed ? GateResult.Passed : GateResult.Failed;
        gates.Add(new(id, result, Evidence.EvidenceSanitizer.Sanitize(reason)));
        return result == GateResult.Passed;
    }

    private static PreflightReport Finish(List<PreflightGate> gates)
    {
        foreach (var id in GateIds.Skip(gates.Count))
        {
            gates.Add(new(id, GateResult.NotReached, "not reached: an earlier gate did not pass"));
        }

        return new PreflightReport(gates);
    }
}
