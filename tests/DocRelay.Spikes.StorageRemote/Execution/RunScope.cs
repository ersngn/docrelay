using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Contracts;
using DocRelay.Spikes.StorageRemote.Results;

namespace DocRelay.Spikes.StorageRemote.Execution;

/// <summary>What the coordinator does after a case, decided per case before the run starts (CR-RTH-02).</summary>
public enum Continuation
{
    /// <summary>Decisive security invariant (runbook §6.3 stop rule): the run continues ONLY if the aggregate
    /// outcome is PASSED. Every other outcome, including a missing implementation, an unavailable role, a partial
    /// implementation, INCONCLUSIVE, BLOCKED, NOT_TESTED, DENIED_CAUSE_UNPROVEN and CHARACTERIZED_LIMITATION,
    /// halts the run.</summary>
    RequirePass,

    /// <summary>Other mandatory row: a FAILED outcome halts the run ("a mandatory failure stops further
    /// spending"); any other non-pass is recorded and the run continues.</summary>
    HaltOnFailure,

    /// <summary>Mechanism-specific or optional row: recorded; the run continues.</summary>
    Record,
}

/// <summary>
/// The runbook §6.3 plan, the decisive cases and the mechanism sets, plus the offline scope validation that
/// runs inside the gate, BEFORE any AWS client or credential source is created (CR-RTH-05).
/// </summary>
public static class RunScope
{
    /// <summary>Group 11 ("mechanism-specific, only if requested in the authorization"), by set name.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> MechanismSets { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        ["D8"] = ["RV-22.2", "RV-24a", "RV-24b", "RV-24c", "RV-24d", "RV-24e", "RV-24f", "RV-24g.0", "RV-24g.1", "RV-24h.1", "RV-25.2"],
        ["D2D4"] = ["RV-34.1", "RV-36.1", "RV-36.2a"],
        ["conditional-writes"] = ["RV-23a", "RV-23b", "RV-23c", "RV-23d", "RV-23e"],
        ["POST"] = ["RV-14"],
        ["optional"] = ["RV-13.6", "RV-13.7", "RV-28", "RV-30"],
    };

    /// <summary>Groups 1–10: required for every full Phase 1 run.</summary>
    public static IReadOnlyList<string> RequiredCore { get; } = RemoteRunCoordinator.Plan.Take(10).SelectMany(g => g).ToList();

    public static Continuation ContinuationFor(string id) =>
        ContractCaseRegistry.DecisiveCases.Contains(id) ? Continuation.RequirePass
        : ContractCaseRegistry.Find(id)?.Class == CaseClass.Mandatory ? Continuation.HaltOnFailure
        : Continuation.Record;

    /// <summary>True when the aggregate outcome allows the run to continue under the case's rule.</summary>
    public static bool MayContinue(string id, CaseStatus aggregate) => ContinuationFor(id) switch
    {
        Continuation.RequirePass => aggregate == CaseStatus.Passed,
        Continuation.HaltOnFailure => aggregate != CaseStatus.Failed,
        _ => true,
    };

    /// <summary>A prerequisite counts as ESTABLISHED only by its actual outcome in this run: an aggregate PASSED,
    /// or a CHARACTERIZED_LIMITATION of a row whose canonical expectation is a recording. Being in scope, partial,
    /// inconclusive, blocked or not tested never establishes it.</summary>
    public static bool Establishes(string id, CaseStatus aggregate) =>
        aggregate == CaseStatus.Passed
        || (aggregate == CaseStatus.CharacterizedLimitation && ContractCaseRegistry.CharacterizationCases.Contains(id));

    /// <summary>
    /// Offline dependency-graph validation: every prerequisite is a known case; the graph (matrix dependencies plus
    /// the decisive-case ordering) has no cycle; within the plan, every prerequisite is scheduled before its
    /// dependent; Category A cases depend only on Category A cases.
    /// </summary>
    public static IReadOnlyList<string> ValidateGraph() => ValidateGraph(id => ContractCaseRegistry.Dependencies(id));

    internal static IReadOnlyList<string> ValidateGraph(Func<string, IReadOnlyList<string>> dependencies)
    {
        var problems = new List<string>();
        var ids = ContractCaseRegistry.Entries.Select(e => e.Id).ToList();
        foreach (var id in ids)
        {
            foreach (var d in dependencies(id))
            {
                var dependency = ContractCaseRegistry.Find(d);
                if (dependency is null)
                {
                    problems.Add($"{id} depends on unknown case {d}");
                    continue;
                }

                if (ContractCaseRegistry.Get(id).Category == "A" && dependency.Category != "A")
                {
                    problems.Add($"{id} (Category A) depends on non-Category-A case {d}");
                }

                var (pid, pd) = (PlanPosition(id), PlanPosition(d));
                if (pid >= 0 && pd >= 0 && pd > pid)
                {
                    problems.Add($"{id} is scheduled before its prerequisite {d}");
                }
            }
        }

        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (FindCycle(id, dependencies, state, []) is { } cycle)
            {
                problems.Add("dependency cycle: " + string.Join(" -> ", cycle));
                break;
            }
        }

        return problems;
    }

    private static List<string>? FindCycle(string id, Func<string, IReadOnlyList<string>> dependencies, Dictionary<string, int> state, List<string> path)
    {
        if (state.GetValueOrDefault(id) == 2)
        {
            return null;
        }

        if (state.GetValueOrDefault(id) == 1)
        {
            return [.. path[path.IndexOf(id)..], id];
        }

        state[id] = 1;
        path.Add(id);
        foreach (var d in dependencies(id).Where(d => ContractCaseRegistry.Find(d) is not null))
        {
            if (FindCycle(d, dependencies, state, path) is { } cycle)
            {
                return cycle;
            }
        }

        path.RemoveAt(path.Count - 1);
        state[id] = 2;
        return null;
    }

    /// <summary>Position in the runbook plan (flattened), or -1.</summary>
    public static int PlanPosition(string id)
    {
        var position = 0;
        foreach (var caseId in RemoteRunCoordinator.Plan.SelectMany(g => g))
        {
            if (caseId == id)
            {
                return position;
            }

            position++;
        }

        return -1;
    }

    /// <summary>Prerequisites of a case: its matrix dependencies plus every decisive case that precedes it in the
    /// plan (the stop rule makes those gate all later spending).</summary>
    public static IReadOnlyList<string> Prerequisites(string id)
    {
        var position = PlanPosition(id);
        return ContractCaseRegistry.Dependencies(id)
            .Concat(ContractCaseRegistry.DecisiveCases.Where(d => d != id && PlanPosition(d) >= 0 && PlanPosition(d) < position))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Offline scope validation. Messages contain case ids and set names only. Rules:
    /// <list type="bullet">
    /// <item>Every scoped id is a known Category A row in the runbook plan; no duplicates.</item>
    /// <item>Mechanism-specific (group 11) and optional (group 12) rows are in scope only when their set is
    /// selected; selected set names must be known.</item>
    /// <item>full-phase1: the scope equals groups 1–10 plus every selected set exactly (nothing silently missing or
    /// added); every scoped case has code; a full run cannot proceed otherwise.</item>
    /// <item>characterization: every scoped case has code (an explicitly chosen narrow case that cannot run is a
    /// scope error, not a later BLOCKED record).</item>
    /// <item>Both: every prerequisite (matrix dependency, preceding decisive case) is in scope, and every
    /// decisive case in scope is COMPLETELY implemented (a partial result can never satisfy the stop rule).</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<string> Validate(RemoteRunConfiguration config, Func<string, ImplementationStatus>? statusOf = null) =>
        [.. ValidateStructure(config), .. ValidateReadiness(config, statusOf)];

    /// <summary>Structure only (run by the gate): ids, plan membership, mechanism selection, full-run coverage
    /// and prerequisite membership. Independent of what is implemented today.</summary>
    public static IReadOnlyList<string> ValidateStructure(RemoteRunConfiguration config)
    {
        var problems = new List<string>();
        var scope = config.CaseScope.ToHashSet(StringComparer.Ordinal);
        var selected = config.SelectedMechanismSets.ToHashSet(StringComparer.Ordinal);
        foreach (var unknownSet in selected.Where(s => !MechanismSets.ContainsKey(s)).Order(StringComparer.Ordinal))
        {
            problems.Add($"unknown mechanism set {unknownSet}");
        }

        var selectable = MechanismSets.Where(kv => selected.Contains(kv.Key)).SelectMany(kv => kv.Value).ToHashSet(StringComparer.Ordinal);
        var known = new List<string>();
        foreach (var id in config.CaseScope.Distinct(StringComparer.Ordinal))
        {
            var entry = ContractCaseRegistry.Find(id);
            if (entry is null || entry.Category != "A" || PlanPosition(id) < 0)
            {
                problems.Add($"{(entry is null ? "unknown case" : id)} is not a Category A case of the Phase 1 plan");
                continue;
            }

            known.Add(id);
            if (!RequiredCore.Contains(id) && !selectable.Contains(id))
            {
                problems.Add($"{id} belongs to a mechanism-specific or optional set that is not selected");
            }
        }

        if (config.RunKind == RunKinds.FullPhase1)
        {
            var required = RequiredCore.Concat(selectable).ToHashSet(StringComparer.Ordinal);
            foreach (var missing in required.Where(id => !scope.Contains(id)).Order(StringComparer.Ordinal))
            {
                problems.Add($"full-phase1 scope is missing required case {missing}");
            }
        }

        foreach (var id in known)
        {
            foreach (var prerequisite in Prerequisites(id).Where(p => !scope.Contains(p)))
            {
                problems.Add($"{id} requires {prerequisite} in the same run");
            }
        }

        return problems;
    }

    /// <summary>Executability (run by the harness before the run attempt is claimed and before any client or
    /// credential source exists): every scoped case has code, and every decisive case is complete.</summary>
    public static IReadOnlyList<string> ValidateReadiness(RemoteRunConfiguration config, Func<string, ImplementationStatus>? statusOf = null)
    {
        statusOf ??= id => ContractCaseRegistry.Find(id)?.Implementation ?? ImplementationStatus.NotYetImplemented;
        var problems = new List<string>();
        foreach (var id in config.CaseScope.Distinct(StringComparer.Ordinal).Where(id => ContractCaseRegistry.Find(id) is not null))
        {
            var status = statusOf(id);
            var completeness = ContractCaseRegistry.CompletenessOf(status);
            if (completeness == CaseCompleteness.NotImplemented)
            {
                problems.Add($"{id} cannot run ({status}); the run cannot proceed with it in scope");
            }

            if (ContractCaseRegistry.DecisiveCases.Contains(id) && completeness != CaseCompleteness.Complete)
            {
                problems.Add($"decisive case {id} is not completely implemented ({status}); the stop rule cannot be satisfied");
            }
        }

        return problems;
    }
}
