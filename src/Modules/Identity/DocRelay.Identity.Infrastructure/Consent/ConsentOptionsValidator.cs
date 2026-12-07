using DocRelay.Identity.Domain.Accounts;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Consent;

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
