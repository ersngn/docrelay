using DocRelay.ArchitectureTests.ModuleRules;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// The registered module cycles (ADR-019 §2.2). <b>It is empty: no module cycle is allowed.</b>
/// <para>An entry is added or widened only by an owner-approved HIGH story design with an independent architect review that cites ADR-019. The entry,
/// its approval and the code that needs it stand in one pull request. That story also proves the duties of Amendment A2.7 per handler on PostgreSQL.
/// No test here can prove them: a re-check for the same workspace, for the caller and in the same transaction, a denial that has no effect, and lock
/// orders that do not deadlock.</para>
/// </summary>
internal static class ModuleCycleRegistry
{
    public static IReadOnlyList<ModuleCycle> Entries { get; } = [];
}

/// <summary>
/// One registered cycle. It is exact in both directions: a member, edge, type, handler method, re-check method or exception that the code does not
/// have fails like one that is missing. Methods are written with their signatures, as <see cref="MethodModel.Key"/> does.
/// </summary>
internal sealed record ModuleCycle
{
    public required IReadOnlyList<string> Members { get; init; }

    /// <summary>Every edge between two members.</summary>
    public required IReadOnlyList<ModuleEdge> Edges { get; init; }

    public required CycleApproval Approval { get; init; }

    /// <summary>What the members lock, in the one order that all of them follow (ADR-019 §2.6, ADR-023).</summary>
    public required IReadOnlyList<string> LockOrder { get; init; }

    /// <summary>The tests on PostgreSQL that interleave opposing operations.</summary>
    public required IReadOnlyList<InterleavingTest> InterleavingTests { get; init; }

    public required LockOrderRows Methods { get; init; }

    public override string ToString() => $"{{{string.Join(", ", Members.Order(StringComparer.Ordinal))}}}";
}

/// <summary>What one member may name from the Contracts of another one.</summary>
internal sealed record ModuleEdge(string Source, string Target, IReadOnlyList<AllowedType> Types);

public enum AllowedKind
{
    /// <summary>An interface, or a type of its public surface.</summary>
    Port,

    /// <summary>A sealed record with the constants <c>Name</c> and <c>SchemaVersion</c>, or a type of its public surface.</summary>
    Event,
}

internal sealed record AllowedType(string FullName, AllowedKind Kind);

/// <summary>Where the owner approved the cycle. That it is genuine is a review matter (ADR-019 §5).</summary>
internal sealed record CycleApproval(string Design, string Commit, DateOnly Date, string OwnerApproval);

/// <summary>
/// A test method with its full name, and the test project that compiles it. The check sees that it exists. The reviewer of a new row looks whether it is
/// skipped or explicit, because then the CI run that is meant to prove it (ADR-019 §2.6) never runs it.
/// </summary>
internal sealed record InterleavingTest(string Project, string Method);

/// <summary>
/// A command handler method that reaches another member's port, and the re-checks approved for this very method. A re-check that is approved for single
/// methods only is such a port call as well. Every method is written as <see cref="MethodModel.Key"/>.
/// </summary>
internal sealed record CommandHandlerRow(string Method, IReadOnlyList<string> Rechecks);

/// <summary>An own method that stands for a re-check, and the re-checks it leads to.</summary>
internal sealed record OwnRecheckRow(string Method, IReadOnlyList<string> LeadsTo);

/// <summary>The only exception there is: one method of a job handler may call one port member without a re-check.</summary>
internal sealed record JobExceptionRow(string Method, string PortMember, string Reason);

/// <summary>The part of a registry entry that the lock-order check reads.</summary>
internal sealed record LockOrderRows(IReadOnlyList<CommandHandlerRow> CommandHandlers, IReadOnlyList<OwnRecheckRow> OwnRechecks, IReadOnlyList<JobExceptionRow> JobExceptions)
{
    public static LockOrderRows None { get; } = new([], [], []);
}
