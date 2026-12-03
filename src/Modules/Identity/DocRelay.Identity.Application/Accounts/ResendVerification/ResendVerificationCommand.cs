using DocRelay.BuildingBlocks.Application.Cqrs;

namespace DocRelay.Identity.Application.Accounts.ResendVerification;

/// <summary>ResendVerification: the email address and an optional locale (absent: the account's locale).</summary>
public sealed record ResendVerificationCommand(string? Email, string? Locale) : ICommand<Acknowledgement>, IPublicRequest
{
    public override string ToString() => $"{nameof(ResendVerificationCommand)} {{ values redacted }}";
}
