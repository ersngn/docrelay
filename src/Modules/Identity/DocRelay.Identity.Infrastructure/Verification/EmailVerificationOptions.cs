using DocRelay.Identity.Domain.Verification;

namespace DocRelay.Identity.Infrastructure.Verification;

/// <summary>
/// Email verification lifecycle (owner decisions D5 and CR-I01-06; section <c>Identity:EmailVerification</c>). The
/// defaults are the owner-approved initial values; validated at start by <see cref="EmailVerificationOptionsValidator"/>.
/// </summary>
public sealed class EmailVerificationOptions
{
    public const string SectionName = "Identity:EmailVerification";

    /// <summary>Lifetime of a verification token and of its outbound message: 24 hours.</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Minimum time between two issued verification tokens for one account (persistent state): 60 seconds.</summary>
    public TimeSpan ResendCooldown { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Persistent per-account issuance cap: at most this many verification tokens (registration and explicit resend
    /// together) within <see cref="IssuanceWindow"/>. Initial owner-proposed default: 3. It adds to the per-IP limits.
    /// </summary>
    public int IssuanceLimit { get; set; } = 3;

    /// <summary>The rolling window of <see cref="IssuanceLimit"/>, judged with the database clock: 15 minutes.</summary>
    public TimeSpan IssuanceWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// <c>max_attempts</c> of a queued verification message (delivery attempts by the future I01-T04 relay). Proposed
    /// default 8, the same bound as the F04 dispatch queue; for owner review with I01-T04.
    /// </summary>
    public int MaxDeliveryAttempts { get; set; } = 8;

    public IssuanceSettings ToIssuanceSettings() => new(TokenLifetime, ResendCooldown, IssuanceLimit, IssuanceWindow);
}
