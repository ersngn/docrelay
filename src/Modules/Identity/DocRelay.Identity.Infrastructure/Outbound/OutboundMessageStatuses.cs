namespace DocRelay.Identity.Infrastructure.Outbound;

/// <summary>Values of <c>identity.outbound_messages.status</c> (ADR-015 §8). The producer only ever writes Queued.</summary>
public static class OutboundMessageStatuses
{
    public const string Queued = "queued";
}
