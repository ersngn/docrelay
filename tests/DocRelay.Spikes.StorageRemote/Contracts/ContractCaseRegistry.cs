namespace DocRelay.Spikes.StorageRemote.Contracts;

public enum CaseClass
{
    Mandatory,
    MechanismSpecific,
    Optional,
}

/// <summary>Implementation status (code), kept separate from execution status (runs).</summary>
public enum ImplementationStatus
{
    ImplementedRemoteNotRun,

    /// <summary>Code exists but does not yet cover every part of the matrix row; the missing parts are listed in
    /// <see cref="CaseEntry.Reason"/>. A partial case can never establish the whole row.</summary>
    ImplementedPartialRemoteNotRun,

    /// <summary>All harness code exists, but a required subcheck is an operator-performed step whose sanitized,
    /// human-reviewed evidence must be supplied and validated before the run (operator evidence handoff). This is
    /// an implemented WORKFLOW, not a verified prerequisite: without valid evidence the gate refuses the scope,
    /// and the operator part is recorded as OPERATOR_OBSERVED, never as harness-observed provider evidence.</summary>
    ImplementedOperatorDependentRemoteNotRun,
    OfflineHelperVerified,
    BlockedDependencyApproval,
    BlockedResourceOrPolicyRequirement,
    OptionalNotImplemented,
    NotYetImplemented,

    /// <summary>The matrix row is Category B/C/D/E: outside the Phase 1 provider-native scope.</summary>
    NotPhase1,
}

/// <summary>Execution status. No case has ever run against AWS; this harness records nothing else.</summary>
public enum ExecutionStatus
{
    NotRun,
}

/// <summary>One row of matrix §2, with its harness implementation status. The registry never authorizes a case.</summary>
public sealed record CaseEntry(
    string Id,
    string Category,
    CaseClass Class,
    string Mechanism,
    string Identities,
    string PositiveControl,
    string NegativeOperation,
    string Invariant,
    string Expected,
    string Evidence,
    ImplementationStatus Implementation,
    string Reason)
{
    public ExecutionStatus Execution => ExecutionStatus.NotRun;
}

/// <summary>How much of a matrix row the code covers. Kept separate from the subcheck outcome and from the
/// aggregate case outcome (CR-RTH-01).</summary>
public enum CaseCompleteness
{
    /// <summary>No executable code (blocked, not yet implemented, optional, or outside Phase 1).</summary>
    NotImplemented,

    /// <summary>Some subchecks of the row are implemented; the rest are listed in the registry reason.</summary>
    Partial,

    /// <summary>Every subcheck of the row is implemented.</summary>
    Complete,
}

/// <summary>Traceability of every matrix §2 row (91 rows: 40 M, 41 MS, 10 O) to the harness.</summary>
public static partial class ContractCaseRegistry
{
    /// <summary>Runbook §6.3 stop rule: the decisive security invariants. Each must be ESTABLISHED (complete
    /// implementation, aggregate PASSED) before any later case may spend; nothing else satisfies them.</summary>
    public static IReadOnlySet<string> DecisiveCases { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "RV-01", "RV-26", "RV-04.2", "RV-05.2", "RV-05.3", "RV-31.1" };

    /// <summary>Rows whose canonical expectation is a recorded observation (matrix §2 "Recorded" /
    /// characterization). Only for these can CHARACTERIZED_LIMITATION be the satisfactory outcome; for every
    /// other row it never establishes the invariant.</summary>
    public static IReadOnlySet<string> CharacterizationCases { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "RV-13.7", "RV-14", "RV-23a", "RV-23d", "RV-23e", "RV-24b", "RV-24g.1", "RV-28", "RV-30", "RV-36.2a" };

    public static IReadOnlyList<CaseEntry> Entries => Generated;

    public static CaseEntry Get(string id) => Generated.Single(e => e.Id == id);

    public static CaseEntry? Find(string id) => Generated.FirstOrDefault(e => e.Id == id);

    public static CaseCompleteness CompletenessOf(ImplementationStatus status) => status switch
    {
        ImplementationStatus.ImplementedRemoteNotRun or ImplementationStatus.ImplementedOperatorDependentRemoteNotRun => CaseCompleteness.Complete,
        ImplementationStatus.ImplementedPartialRemoteNotRun => CaseCompleteness.Partial,
        _ => CaseCompleteness.NotImplemented,
    };

    /// <summary>Matrix "Deps" (and case-only "Positive control") references of a row; empty if none.</summary>
    public static IReadOnlyList<string> Dependencies(string id) =>
        GeneratedDependencies.TryGetValue(id, out var deps) ? deps : [];

    /// <summary>Run-configuration scope ∩ manifest authorization, implemented or not: the coordinator reports every
    /// one of these, so a scoped case that cannot run appears as BLOCKED instead of disappearing.</summary>
    public static IReadOnlyList<string> ScopedIds(IEnumerable<string> scope, IEnumerable<string> authorized)
    {
        var allowed = authorized.ToHashSet(StringComparer.Ordinal);
        return scope.Where(allowed.Contains).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>A future run may execute only implemented ∩ run-configuration scope ∩ manifest-authorized cases.</summary>
    public static IReadOnlyList<string> RunnableIds(IEnumerable<string> scope, IEnumerable<string> authorized)
    {
        var allowed = authorized.ToHashSet(StringComparer.Ordinal);
        return scope.Where(allowed.Contains)
            .Where(id => Generated.Any(e => e.Id == id && e.Implementation is ImplementationStatus.ImplementedRemoteNotRun or ImplementationStatus.ImplementedPartialRemoteNotRun or ImplementationStatus.ImplementedOperatorDependentRemoteNotRun))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Completeness check (offline): duplicates, unknown or missing implementations, ownership, and
    /// statuses that would claim execution or misclassify optional rows.</summary>
    public static IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        foreach (var dup in Generated.GroupBy(e => e.Id).Where(g => g.Count() > 1))
        {
            problems.Add($"duplicate case id {dup.Key}");
        }

        var implemented = Phase1Cases.All.Select(c => c.Id).ToList();
        foreach (var dup in implemented.GroupBy(id => id).Where(g => g.Count() > 1))
        {
            problems.Add($"duplicate implementation {dup.Key}");
        }

        foreach (var id in implemented.Where(id => Generated.All(e => e.Id != id)))
        {
            problems.Add($"implementation for unknown case {id}");
        }

        foreach (var entry in Generated)
        {
            var hasCode = implemented.Contains(entry.Id);
            if (hasCode != entry.Implementation is ImplementationStatus.ImplementedRemoteNotRun or ImplementationStatus.ImplementedPartialRemoteNotRun or ImplementationStatus.ImplementedOperatorDependentRemoteNotRun)
            {
                problems.Add($"{entry.Id}: implementation status does not match the code");
            }

            if (entry.Category != "A" && entry.Implementation != ImplementationStatus.NotPhase1)
            {
                problems.Add($"{entry.Id}: non-A rows must be NotPhase1");
            }

            if (entry.Category == "A" && entry.Implementation == ImplementationStatus.NotPhase1)
            {
                problems.Add($"{entry.Id}: Category A rows cannot be NotPhase1");
            }

            if (entry.Implementation == ImplementationStatus.OptionalNotImplemented && entry.Class != CaseClass.Optional
                && entry.Mechanism != "POST")
            {
                problems.Add($"{entry.Id}: only optional (or the unselected POST mechanism) rows may be OptionalNotImplemented");
            }

            if (string.IsNullOrWhiteSpace(entry.Identities) || string.IsNullOrWhiteSpace(entry.Reason))
            {
                problems.Add($"{entry.Id}: missing ownership or reason");
            }

            if (entry.Category == "A" && string.IsNullOrWhiteSpace(entry.PositiveControl))
            {
                problems.Add($"{entry.Id}: missing positive-control reference");
            }

            if (entry.Execution != ExecutionStatus.NotRun)
            {
                problems.Add($"{entry.Id}: marked as executed");
            }
        }

        foreach (var (id, deps) in GeneratedDependencies)
        {
            if (Generated.All(e => e.Id != id) || deps.Any(d => Generated.All(e => e.Id != d)))
            {
                problems.Add($"{id}: dependency refers to an unknown case");
            }
        }

        foreach (var id in DecisiveCases.Concat(CharacterizationCases).Where(id => Generated.All(e => e.Id != id || e.Category != "A")))
        {
            problems.Add($"{id}: decisive or characterization case is not a Category A row");
        }

        foreach (var id in DecisiveCases.Where(CharacterizationCases.Contains))
        {
            problems.Add($"{id}: a decisive case can never be satisfied by characterization");
        }

        return problems;
    }
}
