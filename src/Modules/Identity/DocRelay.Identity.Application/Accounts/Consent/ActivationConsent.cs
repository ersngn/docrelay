namespace DocRelay.Identity.Application.Accounts.Consent;

/// <summary>
/// What the account holder accepted at activation: the terms version that was compared with the published one, the
/// language the page was shown in (the client's statement), and the marketing-consent version when it was granted.
/// </summary>
public sealed record ActivationConsent(Guid AccountId, string Locale, string TermsVersion, string? MarketingVersion)
{
    public override string ToString() => $"{nameof(ActivationConsent)} {{ redacted }}";
}
