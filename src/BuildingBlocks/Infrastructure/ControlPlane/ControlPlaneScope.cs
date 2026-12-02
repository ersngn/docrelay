namespace DocRelay.BuildingBlocks.Infrastructure.ControlPlane;

/// <summary>
/// The server-established user of the current control-plane unit of work (ADR-015 §2). It is entered at most once
/// per DI scope (no switching), and only with an id the server itself created or looked up (registration, resend),
/// or, from I02, the verified session subject; never a client-supplied id. An anonymous request that has not
/// resolved a user leaves it empty, and <c>app.user_id</c> then stays unset (user-scoped policies match nothing).
/// </summary>
public sealed class ControlPlaneScope
{
    public Guid? UserId { get; private set; }

    public void EnterUser(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A server-established user id is required.", nameof(userId));
        }

        if (UserId is not null)
        {
            throw new InvalidOperationException("The control-plane scope is already set for this unit of work; it never switches users.");
        }

        UserId = userId;
    }
}
