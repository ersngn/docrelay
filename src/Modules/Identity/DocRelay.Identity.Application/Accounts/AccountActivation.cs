namespace DocRelay.Identity.Application.Accounts;

/// <summary>
/// The one initial activation of a pending account (ADR-015 Amendment A2): the verifier's password hash and display
/// name, applied only if the account is still pending with the expected concurrency stamp. The store rotates both
/// stamps in the same statement.
/// </summary>
public sealed record AccountActivation(Guid AccountId, PasswordHash PasswordHash, string DisplayName, string? ExpectedConcurrencyStamp)
{
    public override string ToString() => $"{nameof(AccountActivation)} {{ redacted }}";
}
