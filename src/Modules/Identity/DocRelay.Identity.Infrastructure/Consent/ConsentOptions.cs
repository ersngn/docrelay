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
