using DocRelay.Workspaces.Domain.Bootstrap;

namespace DocRelay.UnitTests.Workspaces;

/// <summary>Phase A's decision table for an existing reservation (ADR-015 §5, A9 R4/R5; D-8, D-9, D-20), every branch.</summary>
public sealed class ReservationResolutionTests
{
    private static readonly ReservedWorkspaceMembership ActiveOwner = new(IsOwner: true, MembershipIsActive: true, WorkspaceIsActive: true);

    private static ReservationSnapshot Snapshot(ReservationStatus status = ReservationStatus.Pending, bool matches = true, bool expired = false, bool live = false) =>
        new(status, matches, expired, live);

    public static TheoryData<ReservationSnapshot, ReservedWorkspaceMembership?, ReservationDecision> Cases => new()
    {
        // Terminal or foreign requests are conflicts whatever the membership (a different payload, a spent key, a failed row).
        { Snapshot(matches: false), ActiveOwner, ReservationDecision.Conflict },
        { Snapshot(ReservationStatus.Completed, matches: false), ActiveOwner, ReservationDecision.Conflict },
        { Snapshot(expired: true), null, ReservationDecision.Conflict },
        { Snapshot(ReservationStatus.Completed, expired: true), ActiveOwner, ReservationDecision.Conflict },
        { Snapshot(ReservationStatus.Failed), null, ReservationDecision.Conflict },
        { Snapshot(ReservationStatus.Failed), ActiveOwner, ReservationDecision.Conflict },
        // Completed: replay only for the current active owner of an active workspace; never a takeover.
        { Snapshot(ReservationStatus.Completed), ActiveOwner, ReservationDecision.Replay },
        { Snapshot(ReservationStatus.Completed), null, ReservationDecision.NotFound },
        { Snapshot(ReservationStatus.Completed), new(false, true, true), ReservationDecision.NotFound },
        { Snapshot(ReservationStatus.Completed), new(true, false, false), ReservationDecision.NotFound },
        { Snapshot(ReservationStatus.Completed), new(true, true, false), ReservationDecision.NotFound },
        // Pending: a committed phase B whose phase C was lost is repaired; any other membership is not authority.
        { Snapshot(), ActiveOwner, ReservationDecision.RepairAndReplay },
        { Snapshot(live: true), ActiveOwner, ReservationDecision.RepairAndReplay },
        { Snapshot(), new(true, false, true), ReservationDecision.NotFound },
        { Snapshot(), new(false, true, true), ReservationDecision.NotFound },
        { Snapshot(), new(true, true, false), ReservationDecision.NotFound },
        // Pending, nothing created: wait for a live lease, take over an expired one.
        { Snapshot(live: true), null, ReservationDecision.InProgress },
        { Snapshot(live: false), null, ReservationDecision.TakeOver },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Decides_every_branch(ReservationSnapshot reservation, ReservedWorkspaceMembership? membership, ReservationDecision expected) =>
        Assert.Equal(expected, ReservationResolution.Decide(reservation, membership));
}
