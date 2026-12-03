namespace DocRelay.Identity.Domain.Verification;

/// <summary>
/// The single authoritative verification issuance rules (ADR-015 Amendments A2/A3), pure and deterministic. The caller
/// evaluates it once, under the account and token row locks, with one database-clock reading.
/// <list type="bullet">
/// <item>Only a pending account receives a token; an unreadable stored state allows nothing (fail closed).</item>
/// <item>Registration never replaces a still-valid token; an explicit resend may.</item>
/// <item>The cooldown since the last issuance must have passed, and fewer than the limit of issuances may lie inside
/// the rolling window: issuances strictly newer than <c>now − window</c> count.</item>
/// <item>Arithmetic is in whole milliseconds, the precision the state stores; configured durations are truncated to
/// milliseconds exactly as the persisted state expects.</item>
/// </list>
/// </summary>
public static class VerificationIssuancePolicy
{
    public static IssuanceDecision Decide(
        bool accountIsPending, StoredVerificationToken stored, DateTimeOffset now, ReissueTrigger trigger, IssuanceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(settings);
        if (!accountIsPending)
        {
            return IssuanceDecision.AccountNotPending;
        }

        if (stored.Status == StoredTokenStatus.Unreadable)
        {
            return IssuanceDecision.StateUnreadable;
        }

        if (stored.State is not { } state)
        {
            return IssuanceDecision.Issue;
        }

        if (state.Consumed)
        {
            return IssuanceDecision.TokenConsumed;
        }

        if (trigger == ReissueTrigger.Registration && state.IsValidAt(now))
        {
            return IssuanceDecision.KeepValidToken;
        }

        if (Milliseconds(now) - Milliseconds(state.IssuedAt) < WholeMilliseconds(settings.Cooldown))
        {
            return IssuanceDecision.CoolingDown;
        }

        return InWindow(state, now, settings).Count >= settings.IssuanceLimit
            ? IssuanceDecision.IssuanceCapReached
            : IssuanceDecision.Issue;
    }

    /// <summary>The times of an issuance at <paramref name="now"/>; only valid after <see cref="Decide"/> returned Issue.</summary>
    public static IssuancePlan Plan(StoredVerificationToken stored, DateTimeOffset now, IssuanceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(settings);
        var issuances = stored.State is { } previous ? InWindow(previous, now, settings) : [];
        issuances.Add(now);
        var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(Milliseconds(now + settings.TokenLifetime));
        return new IssuancePlan(now, expiresAt, issuances);
    }

    /// <summary>
    /// The persistence-boundary re-check under the row locks (defense in depth, ADR-015 Amendments A3.2/A4): whether
    /// <paramref name="next"/> may replace <paramref name="stored"/>, whoever writes it. It uses the rules above, so there
    /// is still one source of the policy:
    /// <list type="bullet">
    /// <item>an unreadable state is never replaced;</item>
    /// <item>a consumption is exactly the stored, still active token, consumed;</item>
    /// <item>an issuance is a fresh active state that <see cref="Decide"/> allows at its own issue time (cooldown and
    /// cap; the registration-only "keep a valid token" rule is a use-case choice, not a persistence invariant), with the
    /// expiry and window history <see cref="Plan"/> prescribes.</item>
    /// </list>
    /// </summary>
    public static bool PermitsTransition(StoredVerificationToken stored, VerificationTokenState next, IssuanceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(settings);
        if (stored.Status == StoredTokenStatus.Unreadable)
        {
            return false;
        }

        if (next.Consumed)
        {
            return stored.State is { Consumed: false } current && next == current.Consume();
        }

        if (Decide(accountIsPending: true, stored, next.IssuedAt, ReissueTrigger.Resend, settings) != IssuanceDecision.Issue)
        {
            return false;
        }

        var plan = Plan(stored, next.IssuedAt, settings);
        return next.ExpiresAt == plan.ExpiresAt && next.Issuances.SequenceEqual(plan.Issuances);
    }

    private static List<DateTimeOffset> InWindow(VerificationTokenState state, DateTimeOffset now, IssuanceSettings settings)
    {
        var windowStart = Milliseconds(now) - WholeMilliseconds(settings.IssuanceWindow);
        return state.Issuances.Where(at => Milliseconds(at) > windowStart).ToList();
    }

    private static long Milliseconds(DateTimeOffset instant) => instant.ToUnixTimeMilliseconds();

    private static long WholeMilliseconds(TimeSpan duration) => (long)duration.TotalMilliseconds;
}
