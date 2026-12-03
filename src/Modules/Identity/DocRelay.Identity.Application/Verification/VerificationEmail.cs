namespace DocRelay.Identity.Application.Verification;

/// <summary>
/// A verification email to queue: the payload is encrypted and bound to the queued row; it expires exactly with the
/// token and becomes available at the database time of the issuance.
/// </summary>
public sealed record VerificationEmail(Guid AccountId, string Recipient, string Locale, string Token, DateTimeOffset ExpiresAt, DateTimeOffset AvailableAt)
{
    public override string ToString() => $"{nameof(VerificationEmail)} {{ redacted }}";
}
