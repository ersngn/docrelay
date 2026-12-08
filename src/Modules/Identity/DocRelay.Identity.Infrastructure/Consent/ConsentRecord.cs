namespace DocRelay.Identity.Infrastructure.Consent;

/// <summary>
/// A row of <c>identity.consent_records</c> (ADR-015 Amendment A5): append-only evidence that the token holder submitted
/// a decision on one document version at activation. The control role only inserts it; mapping the table authorizes no
/// read, update or delete. <c>recorded_at</c> is the database clock and is never written by the application.
/// </summary>
public sealed class ConsentRecord
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Document { get; set; } = "";

    public string Version { get; set; } = "";

    public string Decision { get; set; } = "";

    public string Locale { get; set; } = "";

    public DateTimeOffset RecordedAt { get; set; }
}
