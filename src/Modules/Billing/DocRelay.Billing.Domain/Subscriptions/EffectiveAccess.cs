namespace DocRelay.Billing.Domain.Subscriptions;

/// <summary>The access a subscription gives at one instant (B01 design §5.4).</summary>
public enum AccessState
{
    /// <summary>Any other or unknown status: fail-closed (B03 extends the paid statuses).</summary>
    NotEntitled = 0,

    /// <summary>An unexpired internal trial.</summary>
    Entitled = 1,

    /// <summary>A trial whose end has passed (<c>now ≥ trialEnd</c>).</summary>
    Expired = 2,

    /// <summary>The subscription has ended (<c>ended_at</c> set).</summary>
    Ended = 3,
}

/// <summary>
/// The one effective-access rule shared by the entitlement provider and <c>getSubscription</c> (B01 design §5.4). It is pure:
/// <paramref name="now"/> is always the database time read after the caller's locks (standards §14). No expiry job exists; the
/// rule is evaluated at each read.
/// </summary>
public static class EffectiveAccess
{
    public const string Trialing = "trialing";
    public const string Expired = "expired";

    public static AccessState Of(string? status, DateTimeOffset? trialEnd, DateTimeOffset? endedAt, DateTimeOffset now)
    {
        if (endedAt is not null)
        {
            return AccessState.Ended;
        }

        if (string.Equals(status, Trialing, StringComparison.Ordinal))
        {
            return trialEnd is { } end && now < end ? AccessState.Entitled : AccessState.Expired;
        }

        return AccessState.NotEntitled;
    }

    /// <summary>
    /// The wire status of <c>getSubscription</c>: <c>expired</c> for a trial whose end has passed, otherwise the stored status.
    /// </summary>
    public static string WireStatus(string status, DateTimeOffset? trialEnd, DateTimeOffset? endedAt, DateTimeOffset now) =>
        Of(status, trialEnd, endedAt, now) == AccessState.Expired && string.Equals(status, Trialing, StringComparison.Ordinal)
            ? Expired
            : status;
}
