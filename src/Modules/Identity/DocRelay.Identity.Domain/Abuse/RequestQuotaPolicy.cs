namespace DocRelay.Identity.Domain.Abuse;

/// <summary>
/// The shared per-client quota rules (ADR-015 Amendment A6), pure and deterministic. The store reports how many permits
/// the current fixed window has used, including this request, and when the window ends, both by the database clock.
/// <list type="bullet">
/// <item>A request is allowed while the count, including itself, does not exceed the limit.</item>
/// <item><c>Retry-After</c> is the time to the window's end in whole seconds, rounded up, never below 1 and never above
/// the window.</item>
/// <item>Configured limits are bounded so the store's saturating count (limit + 1) always fits its CHECK constraint.</item>
/// </list>
/// </summary>
public static class RequestQuotaPolicy
{
    public const int MaxPermitLimit = 1_000_000;

    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(1);

    public static bool IsValidLimit(int permitLimit, TimeSpan window) =>
        permitLimit is >= 1 and <= MaxPermitLimit && window >= TimeSpan.FromSeconds(1) && window <= MaxWindow;

    public static bool IsWithinLimit(int permitsUsed, int permitLimit) => permitsUsed <= permitLimit;

    public static TimeSpan RetryAfter(DateTimeOffset windowEndsAt, DateTimeOffset now, TimeSpan window)
    {
        var seconds = Math.Ceiling((windowEndsAt - now).TotalSeconds);
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 1, Math.Ceiling(window.TotalSeconds)));
    }
}
