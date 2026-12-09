namespace DocRelay.Identity.Infrastructure.Sessions;

/// <summary>
/// A row of <c>identity.sessions</c> (I02, ADR-015 A8.1): one business session. The browser holds the random handle;
/// this row holds only its SHA-256, the SHA-256 of the account's security stamp at sign-in, and database-clock times.
/// No ticket, claims or personal data.
/// </summary>
internal sealed class BusinessSession
{
    public const string BusinessAudience = "business";

    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Audience { get; set; } = BusinessAudience;

    public byte[] SecretHash { get; set; } = [];

    public byte[] SecurityStampHash { get; set; } = [];

    public bool Persistent { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastSeenAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public override string ToString() => $"{nameof(BusinessSession)} {{ {Id}, redacted }}";
}
