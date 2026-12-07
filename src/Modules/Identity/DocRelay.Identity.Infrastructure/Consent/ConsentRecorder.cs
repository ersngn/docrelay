using DocRelay.Identity.Application.Accounts.Consent;
using DocRelay.Identity.Domain.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;

namespace DocRelay.Identity.Infrastructure.Consent;

/// <summary>
/// Stages the consent rows of an activation through EF Core; the control-plane transaction flushes them after the
/// activation statement and before the commit, so they exist exactly when the account is confirmed. Each INSERT lists
/// the six granted columns and returns nothing (the role cannot read the table).
/// </summary>
public sealed class ConsentRecorder(IdentityModuleDbContext db) : IConsentRecorder
{
    public void Record(ActivationConsent consent)
    {
        ArgumentNullException.ThrowIfNull(consent);
        ArgumentException.ThrowIfNullOrEmpty(consent.Locale);
        ArgumentException.ThrowIfNullOrEmpty(consent.TermsVersion);
        db.ConsentRecords.Add(Row(consent, ConsentRules.TermsDocument, consent.TermsVersion, ConsentRules.Accepted));
        if (consent.MarketingVersion is { } marketingVersion)
        {
            db.ConsentRecords.Add(Row(consent, ConsentRules.MarketingDocument, marketingVersion, ConsentRules.Granted));
        }
    }

    private static ConsentRecord Row(ActivationConsent consent, string document, string version, string decision) => new()
    {
        Id = Guid.CreateVersion7(),
        UserId = consent.AccountId,
        Document = document,
        Version = version,
        Decision = decision,
        Locale = consent.Locale,
    };
}
