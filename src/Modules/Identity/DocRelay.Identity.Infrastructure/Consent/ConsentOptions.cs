using DocRelay.Identity.Application.Accounts.Consent;
using DocRelay.Identity.Domain.Accounts;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Consent;

/// <summary>
/// The published document versions (ADR-015 Amendment A5). Both are absent by default: without a terms version
/// activation is closed (503), and without a marketing version marketing consent cannot be granted. A deployment sets
/// them only together with the published documents; test environments use visibly synthetic values.
/// </summary>
public sealed class ConsentOptions
{
    public const string SectionName = "Identity:Consent";

    public string? TermsVersion { get; set; }

    public string? MarketingVersion { get; set; }
}

/// <summary>A configured version must have the committed format; an absent one is valid and means closed.</summary>
public sealed class ConsentOptionsValidator : IValidateOptions<ConsentOptions>
{
    public ValidateOptionsResult Validate(string? name, ConsentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.TermsVersion is not null && !ConsentRules.IsVersion(options.TermsVersion))
        {
            failures.Add("Identity:Consent:TermsVersion must be 1 to 40 characters of letters, digits, '.', '_' or '-'.");
        }

        if (options.MarketingVersion is not null && !ConsentRules.IsVersion(options.MarketingVersion))
        {
            failures.Add("Identity:Consent:MarketingVersion must be 1 to 40 characters of letters, digits, '.', '_' or '-'.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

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
