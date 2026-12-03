using DocRelay.BuildingBlocks.Application.Cqrs;

namespace DocRelay.Identity.Application.Accounts.Register;

/// <summary>
/// Register, email-first (ADR-015 Amendment A2): the email address and the resolved application locale only (filled by
/// the client from the F05 locale negotiation, never chosen in the form). No password, no profile.
/// </summary>
public sealed record RegisterCommand(string? Email, string? Locale) : ICommand<Acknowledgement>, IPublicRequest
{
    public override string ToString() => $"{nameof(RegisterCommand)} {{ values redacted }}";
}
