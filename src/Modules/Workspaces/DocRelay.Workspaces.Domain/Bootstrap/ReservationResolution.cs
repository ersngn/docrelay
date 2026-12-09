namespace DocRelay.Workspaces.Domain.Bootstrap;

/// <summary>Stored state of a creation reservation (ADR-015 §3 <c>creation_requests.status</c>).</summary>
public enum ReservationStatus
{
    Pending,
    Completed,
    Failed,
}

/// <summary>
/// What phase A knows about an existing reservation of the caller's (user, key), read under its row lock with the
/// database clock taken after the locks (ADR-015 A9 R1).
/// </summary>
public sealed record ReservationSnapshot(ReservationStatus Status, bool RequestMatches, bool IsExpired, bool LeaseIsLive);

/// <summary>
/// The caller's own view of the reserved workspace, read through <c>membership_self</c> and the directory policy:
/// null when the caller has no membership row in it. <see cref="WorkspaceIsActive"/> is false when the directory does not
/// show the workspace or its status is not active (D-20).
/// </summary>
public sealed record ReservedWorkspaceMembership(bool IsOwner, bool MembershipIsActive, bool WorkspaceIsActive)
{
    public bool IsActiveOwnerOfActiveWorkspace => IsOwner && MembershipIsActive && WorkspaceIsActive;
}

public enum ReservationDecision
{
    /// <summary>Replay: the caller is the current active owner of the completed reservation's active workspace.</summary>
    Replay,

    /// <summary>Phase B committed but phase C was lost: repair the reservation (completed, 201) and replay (R5).</summary>
    RepairAndReplay,

    /// <summary>An earlier attempt crashed or rolled back and its lease expired: take over with a new token, same id.</summary>
    TakeOver,

    /// <summary>409 <c>OPERATION_IN_PROGRESS</c>: another request holds a live lease.</summary>
    InProgress,

    /// <summary>409 <c>IDEMPOTENCY_CONFLICT</c>: a different payload, a spent key (R4) or a terminal failed reservation (D-8).</summary>
    Conflict,

    /// <summary>404 <c>NOT_FOUND</c>: the reservation's workspace exists but the caller is not its current active owner.</summary>
    NotFound,
}

/// <summary>
/// Phase A's decision table for an existing reservation (ADR-015 §5 with Amendment A9; owner decisions D-8 and D-20; replay only for the current active owner, §5).
/// A historical reservation is never authority: replay and repair need the caller to be the current active owner of an
/// active workspace. A completed or failed reservation is never taken over.
/// </summary>
public static class ReservationResolution
{
    public static ReservationDecision Decide(ReservationSnapshot reservation, ReservedWorkspaceMembership? membership)
    {
        ArgumentNullException.ThrowIfNull(reservation);

        if (reservation.Status == ReservationStatus.Failed || reservation.IsExpired || !reservation.RequestMatches)
        {
            return ReservationDecision.Conflict;
        }

        var activeOwner = membership is { IsActiveOwnerOfActiveWorkspace: true };
        if (reservation.Status == ReservationStatus.Completed)
        {
            return activeOwner ? ReservationDecision.Replay : ReservationDecision.NotFound;
        }

        if (activeOwner)
        {
            return ReservationDecision.RepairAndReplay;
        }

        if (membership is not null)
        {
            return ReservationDecision.NotFound;
        }

        return reservation.LeaseIsLive ? ReservationDecision.InProgress : ReservationDecision.TakeOver;
    }
}
