using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Configuration;

/// <summary>
/// Email verification lifecycle (owner decision D5; section <c>Identity:EmailVerification</c>). The defaults are the
/// owner-approved initial values; they do not change password reset, MFA, recipient access or OTP by implication.
/// </summary>
public sealed class EmailVerificationOptions
{
    public const string SectionName = "Identity:EmailVerification";

    /// <summary>Lifetime of a verification token and of its outbound message: 24 hours.</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Minimum time between two issued verification tokens for one account (persistent state): 60 seconds.</summary>
    public TimeSpan ResendCooldown { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Persistent per-account issuance cap (CR-I01-06): at most this many verification tokens (registration and explicit
    /// resend together) within <see cref="IssuanceWindow"/>. Initial owner-proposed default: 3. It adds to, and does not
    /// replace, the per-IP rate limits.
    /// </summary>
    public int IssuanceLimit { get; set; } = 3;

    /// <summary>The rolling window of <see cref="IssuanceLimit"/>, judged with the database clock: 15 minutes.</summary>
    public TimeSpan IssuanceWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// <c>max_attempts</c> of a queued verification message (delivery attempts by the future I01-T04 relay). Proposed
    /// default 8, the same bound as the F04 dispatch queue; for owner review with I01-T04.
    /// </summary>
    public int MaxDeliveryAttempts { get; set; } = 8;
}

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

/// <summary>
/// Versioned HMAC-SHA256 keys for persistent verification-token digests (owner decisions D6/D9; section
/// <c>Identity:VerificationTokens</c>). Supplied by the deployment secret store; never committed or logged. Every
/// digest records its key version, so an older key stays usable for verification until its tokens expire
/// (rotation: add version N+1, switch <see cref="ActiveKeyVersion"/>, remove N after the token lifetime).
/// </summary>
public sealed class VerificationTokenKeyOptions
{
    public const string SectionName = "Identity:VerificationTokens";

    public int ActiveKeyVersion { get; set; }

    /// <summary>Key version (decimal string) → Base64 key material of at least 32 bytes.</summary>
    public Dictionary<string, string> Keys { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// The Data Protection key ring for encrypted outbound payloads (owner decision D9; section
/// <c>Identity:OutboundProtection</c>). Development: an explicitly configured persisted directory outside the
/// repository. Production storage, key encryption at rest, rotation and API/Worker sharing are deployment gates; there
/// is no ephemeral fallback, and without a directory every operation that would write a payload fails closed (503).
/// </summary>
public sealed class OutboundProtectionOptions
{
    public const string SectionName = "Identity:OutboundProtection";

    public string? KeyDirectory { get; set; }
}
