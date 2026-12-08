using DocRelay.Identity.Application.Accounts.Consent;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Consent;

/// <summary>Reads the configured versions; every read is one snapshot of the options.</summary>
public sealed class ConsentPolicy(IOptionsMonitor<ConsentOptions> options) : IConsentPolicy
{
    public ConsentVersions Current
    {
        get
        {
            var snapshot = options.CurrentValue;
            return new ConsentVersions(snapshot.TermsVersion, snapshot.MarketingVersion);
        }
    }
}
