namespace DocRelay.Identity.Application.Accounts.Consent;

/// <summary>
/// What the account holder accepted at activation: the terms version that was compared with the published one, the
/// language the page was shown in (the client's statement), and the marketing-consent version when it was granted.
/// </summary>
public sealed record ActivationConsent(Guid AccountId, string Locale, string TermsVersion, string? MarketingVersion)
{
    public override string ToString() => $"{nameof(ActivationConsent)} {{ redacted }}";
}

/// <summary>
/// Stages the append-only consent records of an activation in the current control-plane transaction (ADR-015 Amendment
/// A5). The records are written with the activation or not at all. Only the activation use case calls this port.
/// </summary>
public interface IConsentRecorder
{
    void Record(ActivationConsent consent);
}
