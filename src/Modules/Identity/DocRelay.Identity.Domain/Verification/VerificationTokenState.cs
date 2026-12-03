namespace DocRelay.Identity.Domain.Verification;

/// <summary>
/// The persisted state of an account's single email-verification token (owner decisions D5/D6, CR-I01-06), immutable.
/// Times are database-clock instants at whole-millisecond precision. <see cref="Issuances"/> holds the issuances inside
/// the rolling window, oldest first, the current one last.
/// </summary>
public sealed record VerificationTokenState(
    VerificationCredential Credential,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    bool Consumed,
    IReadOnlyList<DateTimeOffset> Issuances)
{
    /// <summary>Whether the token can still be consumed at <paramref name="now"/>: active and strictly before its expiry.</summary>
    public bool IsValidAt(DateTimeOffset now) => !Consumed && now < ExpiresAt;

    /// <summary>The single-use transition: the same token, consumed. Issue and expiry are unchanged.</summary>
    public VerificationTokenState Consume() =>
        Consumed ? throw new InvalidOperationException("The verification token is already consumed.") : this with { Consumed = true };

    public override string ToString() => $"{nameof(VerificationTokenState)} {{ redacted }}";
}
