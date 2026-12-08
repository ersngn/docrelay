namespace DocRelay.Identity.Application.Abuse;

/// <summary>What a shared request quota decided for one request (ADR-015 Amendment A6).</summary>
public enum QuotaOutcome
{
    /// <summary>A permit was consumed; the use case may run.</summary>
    Allowed,

    /// <summary>The client's permits for the current window are used up (429).</summary>
    Limited,

    /// <summary>The operation is not ready (its keys are not configured); the quota store was not touched (503).</summary>
    Unavailable,
}

/// <summary>The decision and, for <see cref="QuotaOutcome.Limited"/>, how long until the window ends.</summary>
public sealed record QuotaDecision(QuotaOutcome Outcome, TimeSpan RetryAfter)
{
    public static QuotaDecision Allowed { get; } = new(QuotaOutcome.Allowed, TimeSpan.Zero);

    public static QuotaDecision Unavailable { get; } = new(QuotaOutcome.Unavailable, TimeSpan.Zero);

    public static QuotaDecision Limited(TimeSpan retryAfter) => new(QuotaOutcome.Limited, retryAfter);
}
