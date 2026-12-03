using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Verification;

public sealed class EmailVerificationOptionsValidator : IValidateOptions<EmailVerificationOptions>
{
    public ValidateOptionsResult Validate(string? name, EmailVerificationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.TokenLifetime < TimeSpan.FromMinutes(5) || options.TokenLifetime > TimeSpan.FromDays(7))
        {
            failures.Add("Identity:EmailVerification:TokenLifetime must be between 5 minutes and 7 days.");
        }

        if (options.ResendCooldown < TimeSpan.FromSeconds(1) || options.ResendCooldown > TimeSpan.FromHours(1))
        {
            failures.Add("Identity:EmailVerification:ResendCooldown must be between 1 second and 1 hour.");
        }

        if (options.IssuanceLimit is < 1 or > 10)
        {
            failures.Add("Identity:EmailVerification:IssuanceLimit must be between 1 and 10.");
        }

        if (options.IssuanceWindow < TimeSpan.FromMinutes(1) || options.IssuanceWindow > TimeSpan.FromHours(24))
        {
            failures.Add("Identity:EmailVerification:IssuanceWindow must be between 1 minute and 24 hours.");
        }

        if (options.MaxDeliveryAttempts is < 1 or > 20)
        {
            failures.Add("Identity:EmailVerification:MaxDeliveryAttempts must be between 1 and 20.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
