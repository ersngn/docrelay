using DocRelay.Identity.Domain.Verification;

namespace DocRelay.Identity.Application.Verification;

/// <summary>A newly issued token (the secret sent to the mailbox) and the state that proves it. Never printed.</summary>
public sealed record IssuedVerificationToken(string Token, VerificationTokenState State)
{
    public DateTimeOffset ExpiresAt => State.ExpiresAt;

    public override string ToString() => $"{nameof(IssuedVerificationToken)} {{ redacted }}";
}
