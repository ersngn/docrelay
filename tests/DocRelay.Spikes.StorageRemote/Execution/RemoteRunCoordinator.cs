using System.Diagnostics;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Contracts;
using DocRelay.Spikes.StorageRemote.Evidence;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.Execution;

public sealed record CaseRun(string CaseId, CaseOutcome Outcome);

/// <summary>
/// Security-critical ordering (runbook §6.3) is enforced here, never by xUnit discovery or method names.
/// <list type="bullet">
/// <item>Cases run sequentially in the runbook's groups.</item>
/// <item>Every scoped and authorized case that cannot run (not implemented, blocked) is REPORTED as BLOCKED with the
/// registry reason; nothing silently disappears.</item>
/// <item>A FAILED mandatory case, or a FAILED stop-rule case, halts every later case (no spending to maximize
/// coverage). A stop-rule case in scope that cannot be evaluated also halts the run.</item>
/// <item>An external stop (operator, budget exhaustion) is checked before every case.</item>
/// <item>Adapter exceptions never reach the test runner: they become sanitized INCONCLUSIVE or BLOCKED outcomes.</item>
/// </list>
/// </summary>
public sealed class RemoteRunCoordinator(
    CaseContext context,
    StopController stop,
    EvidenceWriter evidence,
    Func<string, EvidenceRecord> evidenceTemplate,
    bool realProvider)
{
    /// <summary>Runbook §6.3 groups (1–12). Preflight (X-00..X-08, including the probe positive control) runs before.</summary>
    public static readonly IReadOnlyList<IReadOnlyList<string>> Plan =
    [
        ["RV-01", "RV-29", "RV-15.1", "RV-10.4", "RV-23f"],
        ["RV-05.1", "RV-02.1"],
        ["RV-26", "RV-27.1", "RV-27.2", "RV-27.3", "RV-25.1"],
        ["RV-02.2", "RV-02.3", "RV-35", "RV-09.1", "RV-05.4", "RV-20.1"],
        ["RV-04.1", "RV-04.2", "RV-04.3", "RV-04.4", "RV-04.5", "RV-04.6", "RV-04.7"],
        ["RV-05.2", "RV-05.3", "RV-06.1", "RV-18"],
        ["RV-07.1", "RV-07.2", "RV-07.3", "RV-07.4", "RV-07.5", "RV-19", "RV-22.1", "RV-31.1", "RV-08"],
        ["RV-13.1", "RV-13.2", "RV-13.3", "RV-13.4", "RV-13.5", "RV-12", "RV-16"],
        ["RV-10.1", "RV-10.2", "RV-10.3", "RV-11.1", "RV-11.2", "RV-21.1"],
        ["RV-03.1", "RV-15.2", "RV-15.3"],
        ["RV-22.2", "RV-24a", "RV-24b", "RV-24c", "RV-24d", "RV-24e", "RV-24f", "RV-24g.0", "RV-24g.1", "RV-24h.1", "RV-25.2",
         "RV-34.1", "RV-36.1", "RV-36.2a", "RV-23a", "RV-23b", "RV-23c", "RV-23d", "RV-23e", "RV-14"],
        ["RV-13.6", "RV-13.7", "RV-28", "RV-30"],
    ];

    /// <summary>Runbook §6.3 stop rule cases (RV-26 is listed but not implemented: in scope it halts the run).</summary>
    public static readonly IReadOnlySet<string> StopRuleCases =
        new HashSet<string>(StringComparer.Ordinal) { "RV-04.2", "RV-05.2", "RV-05.3", "RV-31.1", "RV-01", "RV-26" };

    /// <param name="scoped">Run-configuration scope ∩ manifest authorization (implemented or not).</param>
    /// <param name="externalStop">Polled before each case (operator stop file, Ctrl-C).</param>
    public async Task<IReadOnlyList<CaseRun>> RunAsync(IReadOnlyList<string> scoped, CancellationToken ct, Func<bool>? externalStop = null)
    {
        var inScope = scoped.ToHashSet(StringComparer.Ordinal);
        var implementations = Phase1Cases.All.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var results = new List<CaseRun>();
        string? halt = null;
        foreach (var id in Plan.SelectMany(group => group).Where(inScope.Contains))
        {
            if (externalStop?.Invoke() == true)
            {
                stop.RequestStop("operator stop signal");
            }

            if (halt is not null || stop.IsStopped)
            {
                results.Add(Record(id, CaseOutcome.NotTested(halt ?? $"stop active: {stop.Reason}"), 0, null));
                continue;
            }

            if (!implementations.TryGetValue(id, out var implementation))
            {
                var entry = ContractCaseRegistry.Entries.FirstOrDefault(e => e.Id == id);
                results.Add(Record(id, CaseOutcome.Blocked($"{entry?.Implementation}: {entry?.Reason ?? "unknown case"}"), 0, null));
                if (StopRuleCases.Contains(id))
                {
                    halt = $"run halted: stop-rule case {id} is in scope but cannot be evaluated";
                }

                continue;
            }

            var watch = Stopwatch.StartNew();
            var outcome = await RunOneAsync(implementation, ct);
            results.Add(Record(id, outcome, watch.ElapsedMilliseconds, implementation.Identities.FirstOrDefault()));
            var mandatory = ContractCaseRegistry.Entries.Any(e => e.Id == id && e.Class == CaseClass.Mandatory);
            if (outcome.Status == CaseStatus.Failed && (StopRuleCases.Contains(id) || mandatory))
            {
                halt = $"run halted by the stop rule after {id} failed";
            }
        }

        return results;
    }

    private async Task<CaseOutcome> RunOneAsync(IContractCase implementation, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        try
        {
            return await implementation.RunAsync(context, linked.Token);
        }
        catch (RoleUnavailableException ex)
        {
            return CaseOutcome.Blocked($"identity {RoleAliases.Name(ex.Role)} has no session");
        }
        catch (OperationCanceledException)
        {
            return CaseOutcome.NotTested("cancelled (stop or timeout)");
        }
        catch (InvalidOperationException) when (stop.IsStopped)
        {
            return CaseOutcome.NotTested("stop active: no new grants");
        }
#pragma warning disable CA1031 // Adapter failures must never escape unsanitized into test output.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new CaseOutcome(CaseStatus.Inconclusive, $"unexpected {ex.GetType().Name} (details withheld)");
        }
    }

    private CaseRun Record(string id, CaseOutcome outcome, long durationMs, RoleAlias? identity)
    {
        var template = evidenceTemplate(id);
        evidence.Write(template with
        {
            Outcome = outcome.Status,
            Class = outcome.Status switch
            {
                CaseStatus.Passed => realProvider ? EvidenceClass.VerifiedRemoteSynthetic : EvidenceClass.OfflineFakeOnly,
                CaseStatus.CharacterizedLimitation => EvidenceClass.CharacterizedLimitation,
                CaseStatus.Failed => EvidenceClass.Failed,
                CaseStatus.Blocked => EvidenceClass.Blocked,
                CaseStatus.DeniedCauseUnproven => EvidenceClass.DeniedCauseUnproven,
                CaseStatus.Inconclusive => EvidenceClass.Inconclusive,
                _ => EvidenceClass.NotTested,
            },
            IdentityAlias = identity is { } role ? RoleAliases.Name(role) : template.IdentityAlias,
            HttpStatus = outcome.HttpStatus,
            ErrorCode = outcome.ErrorCode,
            Detail = outcome.Detail,
            DurationMilliseconds = durationMs,
            Reason = outcome.Reason,
            FromRealProvider = realProvider,
        });
        return new CaseRun(id, outcome);
    }
}
