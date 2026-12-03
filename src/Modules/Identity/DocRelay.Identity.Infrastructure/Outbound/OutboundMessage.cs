namespace DocRelay.Identity.Infrastructure.Outbound;

/// <summary>
/// A row of <c>identity.outbound_messages</c> (ADR-015 §8), the pre-workspace email queue. The control role only
/// inserts it (exact columns, <c>outbound_self_insert</c> policy); the relay (I01-T04, <c>docrelay_mailer</c>) owns the
/// delivery columns. Mapping the table authorizes no read: the control role cannot select the payload.
/// </summary>
public sealed class OutboundMessage
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Kind { get; set; } = "";

    public string RecipientEmail { get; set; } = "";

    public string Locale { get; set; } = "";

    public byte[] Payload { get; set; } = [];

    public int KeyVersion { get; set; }

    public string Status { get; set; } = "";

    public int AttemptCount { get; set; }

    public int MaxAttempts { get; set; }

    public DateTimeOffset AvailableAt { get; set; }

    public DateTimeOffset? LeaseUntil { get; set; }

    public Guid? LeaseToken { get; set; }

    public string? LastErrorCode { get; set; }

    public DateTimeOffset? SentAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(OutboundMessage)} {{ redacted }}";
}
