namespace DocRelay.Identity.Infrastructure.Outbound;

/// <summary>Values of <c>identity.outbound_messages.kind</c> (ADR-015 §8; the CHECK constraint lists all three).</summary>
public static class OutboundMessageKinds
{
    public const string EmailVerification = "email_verification";
}
