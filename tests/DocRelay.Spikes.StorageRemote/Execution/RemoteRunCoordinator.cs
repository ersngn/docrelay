using System.Diagnostics;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Contracts;
using DocRelay.Spikes.StorageRemote.Evidence;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.Execution;

/// <summary>One case of a run, with three separate facts (CR-RTH-01): what the implemented subchecks returned
/// (<see cref="Subchecks"/>), how much of the matrix row the code covers (<see cref="Completeness"/>), and the
/// aggregate case outcome (<see cref="Outcome"/>) used for evidence, continuation and the final verdict.</summary>
public sealed record CaseRun(string CaseId, CaseOutcome Outcome, CaseOutcome Subchecks, CaseCompleteness Completeness, string MissingSubchecks);

/// <summary>
/// Security-critical ordering (runbook §6.3) is enforced here, never by xUnit discovery or method names.
/// <list type="bullet">
/// <item>Cases run sequentially in the runbook's groups.</item>
/// <item>Every scoped case that cannot run is REPORTED (BLOCKED, with the registry reason); nothing silently
/// disappears. Every case after a halt is reported NOT_TESTED with the halt reason.</item>
/// <item>A partially implemented row whose implemented subchecks all passed is aggregated as INCOMPLETE, never
/// PASSED. A CHARACTERIZED_LIMITATION establishes only rows whose canonical expectation is a recorded
/// observation; elsewhere it aggregates as INCONCLUSIVE.</item>
/// <item>Continuation is explicit per case (<see cref="RunScope.ContinuationFor"/>): a decisive case must be
/// PASSED, a mandatory FAILED halts, other rows are recorded.</item>
/// <item>The operator signal is monitored DURING cases at a bounded interval; a stop cancels waits and eligible
/// in-flight requests.</item>
/// <item>Adapter exceptions never reach the test runner: they become sanitized INCONCLUSIVE or BLOCKED outcomes.</item>
/// </list>
/// </summary>
public sealed class RemoteRunCoordinator(
    CaseContext context,
    StopController stop,
    EvidenceWriter evidence,
    Func<string, EvidenceRecord> evidenceTemplate,
    bool realProvider,
    Func<string, ImplementationStatus>? statusOf = null,
    TimeSpan? monitorInterval = null,
    Func<IReadOnlyList<RoleAlias>, CancellationToken, Task>? prepareIdentities = null)
{
    /// <summary>Runbook §6.3 groups (1–12). Preflight (X-00..X-08, including the probe positive control) runs before.
    /// Within a group, every matrix prerequisite runs before its dependents (RV-04.3 before RV-04.2; RV-24a before
    /// RV-22.2); the offline graph check enforces this.</summary>
    public static readonly IReadOnlyList<IReadOnlyList<string>> Plan =
    [
        ["RV-01", "RV-29", "RV-15.1", "RV-10.4", "RV-23f"],
        ["RV-05.1", "RV-02.1"],
        ["RV-26", "RV-27.1", "RV-27.2", "RV-27.3", "RV-25.1"],
        ["RV-02.2", "RV-02.3", "RV-35", "RV-09.1", "RV-05.4", "RV-20.1"],
        ["RV-04.1", "RV-04.3", "RV-04.2", "RV-04.4", "RV-04.5", "RV-04.6", "RV-04.7"],
        ["RV-05.2", "RV-05.3", "RV-06.1", "RV-18"],
        ["RV-07.1", "RV-07.2", "RV-07.3", "RV-07.4", "RV-07.5", "RV-19", "RV-22.1", "RV-31.1", "RV-08"],
        ["RV-13.1", "RV-13.2", "RV-13.3", "RV-13.4", "RV-13.5", "RV-12", "RV-16"],
        ["RV-10.1", "RV-10.2", "RV-10.3", "RV-11.1", "RV-11.2", "RV-21.1"],
        ["RV-03.1", "RV-15.2", "RV-15.3"],
        ["RV-24a", "RV-22.2", "RV-24b", "RV-24c", "RV-24d", "RV-24e", "RV-24f", "RV-24g.0", "RV-24g.1", "RV-24h.1", "RV-25.2",
         "RV-34.1", "RV-36.1", "RV-36.2a", "RV-23a", "RV-23b", "RV-23c", "RV-23d", "RV-23e", "RV-14"],
        ["RV-13.6", "RV-13.7", "RV-28", "RV-30"],
    ];

    /// <param name="scoped">Validated run scope (the gate already checked prerequisites and completeness).</param>
    /// <param name="externalStop">The operator signal (STOP file, Ctrl-C), monitored during cases.</param>
    public async Task<IReadOnlyList<CaseRun>> RunAsync(IReadOnlyList<string> scoped, CancellationToken ct, Func<bool>? externalStop = null)
    {
        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitor = externalStop is null
            ? Task.CompletedTask
            : StopMonitor.RunAsync(externalStop, stop, monitorInterval ?? StopMonitor.DefaultInterval, Task.Delay, monitorCts.Token);
        try
        {
            return await RunCasesAsync(scoped, ct, externalStop);
        }
        finally
        {
            await monitorCts.CancelAsync();
            await monitor;
        }
    }

    private async Task<IReadOnlyList<CaseRun>> RunCasesAsync(IReadOnlyList<string> scoped, CancellationToken ct, Func<bool>? externalStop)
    {
        var lookup = statusOf ?? (id => ContractCaseRegistry.Find(id)?.Implementation ?? ImplementationStatus.NotYetImplemented);
        var inScope = scoped.ToHashSet(StringComparer.Ordinal);
        var implementations = Phase1Cases.All.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var results = new List<CaseRun>();
        var outcomes = new Dictionary<string, CaseStatus>(StringComparer.Ordinal);
        string? halt = null;
        foreach (var id in Plan.SelectMany(group => group).Where(inScope.Contains))
        {
            var status = lookup(id);
            var completeness = ContractCaseRegistry.CompletenessOf(status);
            var missing = completeness == CaseCompleteness.Complete ? string.Empty : ContractCaseRegistry.Find(id)?.Reason ?? "unknown case";
            if (externalStop?.Invoke() == true)
            {
                stop.RequestStop("operator stop signal");
            }

            if (halt is not null || stop.IsStopped)
            {
                var notRun = CaseOutcome.NotTested(halt ?? $"stop active: {stop.Reason}");
                results.Add(Record(id, notRun, notRun, completeness, missing, 0, null));
                continue;
            }

            CaseOutcome subchecks;
            long duration = 0;
            RoleAlias? identity = null;

            // A prerequisite must have been ESTABLISHED in this run; scope membership is not enough.
            var unmet = RunScope.Prerequisites(id).Where(inScope.Contains).FirstOrDefault(p => !RunScope.Establishes(p, outcomes.GetValueOrDefault(p, CaseStatus.NotTested)));
            if (unmet is not null)
            {
                subchecks = CaseOutcome.NotTested($"prerequisite {unmet} was not established ({outcomes.GetValueOrDefault(unmet, CaseStatus.NotTested)})");
            }
            else if (completeness == CaseCompleteness.NotImplemented || !implementations.TryGetValue(id, out var implementation))
            {
                subchecks = CaseOutcome.Blocked($"{status}: {missing}");
            }
            else
            {
                if (prepareIdentities is not null)
                {
                    await prepareIdentities(implementation.Identities, ct);
                }

                var watch = Stopwatch.StartNew();
                subchecks = await RunOneAsync(implementation, ct);
                duration = watch.ElapsedMilliseconds;
                identity = implementation.Identities.FirstOrDefault();
            }

            var aggregate = Aggregate(id, subchecks, completeness, missing);
            outcomes[id] = aggregate.Status;
            results.Add(Record(id, aggregate, subchecks, completeness, missing, duration, identity));
            if (!RunScope.MayContinue(id, aggregate.Status))
            {
                halt = RunScope.ContinuationFor(id) == Continuation.RequirePass
                    ? $"run halted: decisive case {id} was not established ({aggregate.Status})"
                    : $"run halted by the stop rule after mandatory case {id} failed";
            }
        }

        return results;
    }

    /// <summary>CR-RTH-01/02: the aggregate outcome of a case from its subcheck outcome and completeness.</summary>
    public static CaseOutcome Aggregate(string id, CaseOutcome subchecks, CaseCompleteness completeness, string missing)
    {
        if (subchecks.Status == CaseStatus.CharacterizedLimitation && !ContractCaseRegistry.CharacterizationCases.Contains(id))
        {
            return subchecks with { Status = CaseStatus.Inconclusive, Reason = $"a characterization cannot establish this invariant: {subchecks.Reason}" };
        }

        if (completeness == CaseCompleteness.Partial && subchecks.Status is CaseStatus.Passed or CaseStatus.CharacterizedLimitation)
        {
            return subchecks with { Status = CaseStatus.Incomplete, Reason = $"implemented subchecks {subchecks.Status}; row not closed ({missing})" };
        }

        return subchecks;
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

    private CaseRun Record(string id, CaseOutcome outcome, CaseOutcome subchecks, CaseCompleteness completeness, string missing, long durationMs, RoleAlias? identity)
    {
        var template = evidenceTemplate(id);
        if (OperatorEvidenceValidator.OperatorDependentCases.Contains(id) && context.OperatorEvidence is not null && outcome.Status != CaseStatus.NotTested)
        {
            // The operator part as its own record and class: never merged into harness-observed evidence.
            var operatorPart = OperatorEvidenceValidator.Summarize(id, context.OperatorEvidence, context.Manifest);
            evidence.Write(template with
            {
                Outcome = operatorPart.Status,
                Class = id == "RV-01" ? EvidenceClass.OperatorObserved : EvidenceClass.SimulatedPolicyEvaluation,
                Reason = operatorPart.Reason,
                FromRealProvider = false,
            });
        }

        evidence.Write(template with
        {
            Outcome = outcome.Status,
            Class = outcome.Status switch
            {
                CaseStatus.Passed => realProvider ? EvidenceClass.VerifiedRemoteSynthetic : EvidenceClass.OfflineFakeOnly,
                CaseStatus.Incomplete => realProvider ? EvidenceClass.PartialRemoteSynthetic : EvidenceClass.OfflineFakeOnly,
                CaseStatus.CharacterizedLimitation => realProvider ? EvidenceClass.CharacterizedLimitation : EvidenceClass.OfflineFakeOnly,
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
            Completeness = completeness switch
            {
                CaseCompleteness.Complete => EvidenceCompleteness.Complete,
                CaseCompleteness.Partial => EvidenceCompleteness.Partial,
                _ => EvidenceCompleteness.NotImplemented,
            },
            SubcheckOutcome = subchecks.Status,
            MissingSubchecks = missing,
        });
        return new CaseRun(id, outcome, subchecks, completeness, missing);
    }
}
