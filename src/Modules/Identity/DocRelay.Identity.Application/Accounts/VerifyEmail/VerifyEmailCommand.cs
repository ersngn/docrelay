using DocRelay.BuildingBlocks.Application.Cqrs;

namespace DocRelay.Identity.Application.Accounts.VerifyEmail;

/// <summary>
/// VerifyEmail = account activation (ADR-015 Amendment A2): the single-use token plus the mailbox owner's initial
/// display name and password, and what they accepted at that step (Amendment A5): the terms, in the version and
/// language the page showed, and optionally marketing consent in its own version.
/// </summary>
public sealed record VerifyEmailCommand(
    string? Token,
    string? DisplayName,
    string? Password,
    bool? AcceptTerms,
    string? TermsVersion,
    string? Locale,
    bool? MarketingConsent = null,
    string? MarketingConsentVersion = null) : ICommand<Acknowledgement>, IPublicRequest
{
    public override string ToString() => $"{nameof(VerifyEmailCommand)} {{ values redacted }}";
}
