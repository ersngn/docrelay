namespace DocRelay.Workspaces.Application.Bootstrap;

public enum BootstrapMode
{
    Create,
    Replay,
}

/// <summary>
/// The per-request outcome of phase A (ADR-015 §5 step 5, Amendment A9 R3). Written only by
/// <see cref="WorkspaceBootstrapAuthorizer"/> (architecture guardrail); the handler reads it and never re-derives anything
/// from the request. The lease token stays here: it is never part of a decision, response, log or event.
/// </summary>
public sealed class WorkspaceBootstrapState
{
    public BootstrapMode? Mode { get; private set; }

    public Guid ReservationId { get; private set; }

    public Guid WorkspaceId { get; private set; }

    public Guid UserId { get; private set; }

    internal Guid LeaseToken { get; private set; }

    /// <summary>The delay a 429 or a retryable 409 tells the client to wait (the HTTP edge writes <c>Retry-After</c>).</summary>
    public TimeSpan? RetryAfter { get; private set; }

    internal void Record(BootstrapMode mode, Guid reservationId, Guid workspaceId, Guid userId, Guid leaseToken)
    {
        if (Mode is not null)
        {
            throw new InvalidOperationException("The bootstrap outcome is recorded once per request.");
        }

        Mode = mode;
        ReservationId = reservationId;
        WorkspaceId = workspaceId;
        UserId = userId;
        LeaseToken = leaseToken;
    }

    internal void AskToRetryAfter(TimeSpan delay) => RetryAfter = delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay;
}
