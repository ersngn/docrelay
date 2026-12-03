namespace DocRelay.Identity.Domain.Verification;

/// <summary>
/// The verification issuance parameters (owner decisions D5 and CR-I01-06): token lifetime (24 h), cooldown between
/// issuances (60 s), and the per-account cap (3 issuances within a rolling 15 minutes). Validated by the options.
/// </summary>
public sealed record IssuanceSettings(TimeSpan TokenLifetime, TimeSpan Cooldown, int IssuanceLimit, TimeSpan IssuanceWindow);
