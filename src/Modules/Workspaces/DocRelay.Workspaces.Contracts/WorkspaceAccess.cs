namespace DocRelay.Workspaces.Contracts;

/// <summary>
/// The authenticated caller's membership in one workspace, as the control-plane directory reads it (C01, owner-approved
/// port). Wire values: role <c>owner|admin|member|viewer</c>; statuses <c>active</c> or another value.
/// </summary>
public sealed record WorkspaceAccess(string Role, string MembershipStatus, string? WorkspaceStatus)
{
    public const string Active = "active";
    public const string Viewer = "viewer";

    /// <summary>An active membership in an active workspace; anything else is treated as no access (404).</summary>
    public bool IsActiveMemberOfActiveWorkspace => MembershipStatus == Active && WorkspaceStatus == Active;

    /// <summary>Owner, Admin and Member may change workspace data; Viewer may not (W04 "Viewer mutasyon yapamaz").</summary>
    public bool MayWrite => Role is "owner" or "admin" or "member";
}

/// <summary>
/// Reads the <b>current request's authenticated business user's</b> membership in <paramref name="workspaceId"/> through the
/// control-plane directory (ADR-015 §4). The user is never a parameter: the implementation derives it from the request actor,
/// so this port is not a general per-user lookup. Returns null when the caller has no membership (or is not a business user).
/// Used by authorizers, before any tenant scope exists.
/// </summary>
public interface IWorkspaceAccessQuery
{
    Task<WorkspaceAccess?> FindForCurrentUserAsync(Guid workspaceId, CancellationToken cancellationToken);
}

public enum MembershipGuardResult
{
    Allowed,

    /// <summary>No active membership, or the workspace is not active: indistinguishable from a missing workspace (404).</summary>
    NotFound,

    /// <summary>An active member whose role may not write (Viewer): 403.</summary>
    Forbidden,
}

/// <summary>
/// Re-checks, <b>inside the operation's tenant transaction</b>, that the current request's user still holds an active
/// write-capable membership in the entered workspace, and share-locks that membership row until the transaction ends
/// (RS-37), so a concurrent revocation or downgrade serializes against the protected operation. Every protected mutation
/// and idempotent replay calls it (ARCH-02). Fails closed when no tenant unit of work is active.
/// <para>Write policy (security review N-2): Owner, Admin and Member may write; Viewer may not. That is the C01 Contacts policy
/// (UX-D07, Contacts part). An operation restricted to fewer roles (Owner- or Admin-only) must not rely on this port alone:
/// it re-checks the role itself or extends the port by an approved change.</para>
/// </summary>
public interface IWorkspaceMembershipGuard
{
    Task<MembershipGuardResult> RevalidateWriteAsync(CancellationToken cancellationToken);
}
