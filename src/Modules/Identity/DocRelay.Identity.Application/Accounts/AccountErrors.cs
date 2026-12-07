using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.Identity.Application.Accounts;

/// <summary>The stable account errors (RFC 9457 codes via the shared problem catalog; TR/EN text in resources).</summary>
public static class AccountErrors
{
    /// <summary>503 before any account lookup when verification cannot be issued or checked (keys, key ring).</summary>
    public static Error Unavailable { get; } = new(ErrorCodes.ServiceUnavailable);

    /// <summary>
    /// The one safe error for every invalid, expired, replayed, wrong-purpose or unknown-account token (owner decision
    /// D3): 400 VALIDATION_FAILED, field <c>token</c>, code INVALID. It reveals neither the token state nor the account.
    /// </summary>
    public static Error InvalidToken { get; } = Error.Validation([new FieldError("token", FieldErrorCodes.Invalid)]);

    /// <summary>
    /// The terms were not accepted (ADR-015 Amendment A5). The request validator answers the same; the use case checks it
    /// again so that no path can confirm an account, or record an acceptance, without an explicit acceptance.
    /// </summary>
    public static Error TermsNotAccepted { get; } = Error.Validation([new FieldError("acceptTerms", FieldErrorCodes.Required)]);

    /// <summary>The terms version the client displayed is not the published one (ADR-015 Amendment A5).</summary>
    public static Error StaleTermsVersion { get; } = Error.Validation([new FieldError("termsVersion", FieldErrorCodes.Invalid)]);

    /// <summary>Marketing consent was granted although no marketing-consent version is published.</summary>
    public static Error MarketingConsentClosed { get; } = Error.Validation([new FieldError("marketingConsent", FieldErrorCodes.Invalid)]);

    /// <summary>The marketing-consent version the client displayed is not the published one.</summary>
    public static Error StaleMarketingVersion { get; } = Error.Validation([new FieldError("marketingConsentVersion", FieldErrorCodes.Invalid)]);
}
