namespace DocRelay.Identity.Application.Abuse;

/// <summary>The decision and, for <see cref="QuotaOutcome.Limited"/>, how long until the window ends.</summary>
public sealed record QuotaDecision(QuotaOutcome Outcome, TimeSpan RetryAfter)
{
    public static QuotaDecision Allowed { get; } = new(QuotaOutcome.Allowed, TimeSpan.Zero);

    public static QuotaDecision Unavailable { get; } = new(QuotaOutcome.Unavailable, TimeSpan.Zero);

    public static QuotaDecision Limited(TimeSpan retryAfter) => new(QuotaOutcome.Limited, retryAfter);
}
